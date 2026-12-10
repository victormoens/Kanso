using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32;

namespace Kanso.Shell;

/// <summary>
/// Starts Kanso at sign-in through a per-user Task Scheduler logon task. Explorer starts Run-key entries
/// late and one after another (on a busy sign-in about two minutes after the desktop appeared); a logon
/// task starts right at sign-in. Registering needs no elevation. If it fails, the Run key is used instead.
/// </summary>
public static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = "Kanso";
    const int TASK_CREATE_OR_UPDATE = 6, TASK_LOGON_INTERACTIVE_TOKEN = 3;

    static string TaskName => $"Kanso ({Environment.UserName})";

    public static void Apply(bool enabled)
    {
        string? exe = Environment.ProcessPath;
        if (enabled && exe != null)
        {
            if (EnsureTask(exe)) SetRunValue(null);
            else SetRunValue(exe);
        }
        else
        {
            DeleteTask();
            SetRunValue(null);
        }
    }

    static void ReleaseCom(object? obj)
    {
        if (obj != null && Marshal.IsComObject(obj))
            try { Marshal.ReleaseComObject(obj); } catch { }
    }

    static dynamic RootFolder()
    {
        object? svcObj = null;
        try
        {
            svcObj = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
            dynamic svc = svcObj;
            svc.Connect();
            return svc.GetFolder("\\");
        }
        finally { ReleaseCom(svcObj); }
    }

    /// <summary>Registers the task unless an enabled one already starts this exe. False if that failed.</summary>
    static bool EnsureTask(string exe)
    {
        object? folderObj = null;
        object? registeredObj = null;
        try
        {
            folderObj = RootFolder();
            dynamic folder = folderObj;
            object? taskObj = null;
            object? defObj = null;
            object? actionsObj = null;
            object? actionObj = null;
            try
            {
                taskObj = folder.GetTask(TaskName);
                dynamic t = taskObj;
                if (t.Enabled)
                {
                    defObj = t.Definition;
                    dynamic def = defObj;
                    actionsObj = def.Actions;
                    dynamic actions = actionsObj;
                    actionObj = actions.Item(1);
                    dynamic action = actionObj;
                    if (string.Equals((string)action.Path, exe, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { } // not registered yet
            finally
            {
                ReleaseCom(actionObj);
                ReleaseCom(actionsObj);
                ReleaseCom(defObj);
                ReleaseCom(taskObj);
            }
            registeredObj = folder.RegisterTask(TaskName, TaskXml(exe), TASK_CREATE_OR_UPDATE, null, null, TASK_LOGON_INTERACTIVE_TOKEN);
            return true;
        }
        catch { return false; }
        finally
        {
            ReleaseCom(registeredObj);
            ReleaseCom(folderObj);
        }
    }

    static void DeleteTask()
    {
        object? folderObj = null;
        try
        {
            folderObj = RootFolder();
            dynamic folder = folderObj;
            folder.DeleteTask(TaskName, 0);
        }
        catch { }
        finally { ReleaseCom(folderObj); }
    }

    /// <summary>Sets the Run-key entry, or removes it when <paramref name="exe"/> is null.</summary>
    static void SetRunValue(string? exe)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (key == null) return;
            if (exe != null) key.SetValue(RunValue, $"\"{exe}\"");
            else key.DeleteValue(RunValue, false);
        }
        catch { }
    }

    /// <summary>
    /// The defaults of a new task would hurt here: below-normal priority (7), no start on battery, a 72-hour
    /// time limit. Priority 4 is the normal priority class.
    /// </summary>
    static string TaskXml(string exe)
    {
        using var id = WindowsIdentity.GetCurrent();
        string user = SecurityElement.Escape(id.Name);
        string cmd = SecurityElement.Escape(exe);
        string dir = SecurityElement.Escape(Path.GetDirectoryName(exe) ?? "");
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Starts the Kanso desktop organizer when you sign in.</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>4</Priority>
              </Settings>
              <Actions Context="Author"><Exec><Command>{cmd}</Command><WorkingDirectory>{dir}</WorkingDirectory></Exec></Actions>
            </Task>
            """;
    }
}
