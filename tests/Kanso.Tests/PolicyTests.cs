using System;
using Microsoft.Win32;
using Kanso.Core;
using Xunit;

namespace Kanso.Tests;

public sealed class PolicyTests : IDisposable
{
    readonly string _rootPath = $@"Software\Kanso.UnitTests.{Guid.NewGuid():N}";

    public void Dispose()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(_rootPath, throwOnMissingSubKey: false); } catch { }
    }

    [Fact]
    public void Read_HklmOverridesHkcuPerValue_AndParsesTypes()
    {
        using var machineRoot = Registry.CurrentUser.CreateSubKey(_rootPath + @"\Machine", writable: true)!;
        using var userRoot = Registry.CurrentUser.CreateSubKey(_rootPath + @"\User", writable: true)!;

        using (var userPolicy = userRoot.CreateSubKey("Policy", writable: true)!)
        {
            userPolicy.SetValue("ConfigPath", @"%TEMP%\user.kanso", RegistryValueKind.String);
            userPolicy.SetValue("ConfigName", "UserConfig", RegistryValueKind.String);
            userPolicy.SetValue("LockLayout", 0, RegistryValueKind.DWord);
            userPolicy.SetValue("LockContents", "true", RegistryValueKind.String);
            userPolicy.SetValue("DisableSettings", "1", RegistryValueKind.String);
            userPolicy.SetValue("ForceStartWithWindows", "invalid-bool", RegistryValueKind.String);
        }

        using (var machinePolicy = machineRoot.CreateSubKey("Policy", writable: true)!)
        {
            machinePolicy.SetValue("ConfigName", "CorpConfig", RegistryValueKind.String);
            machinePolicy.SetValue("LockLayout", 1, RegistryValueKind.DWord);
            machinePolicy.SetValue("ReapplyConfigAtLogon", "false", RegistryValueKind.String);
        }

        var policy = Policy.Read(machineRoot, userRoot, "Policy");

        Assert.True(policy.Any);
        Assert.Equal(System.IO.Path.Combine(Environment.GetEnvironmentVariable("TEMP")!, "user.kanso"), policy.ConfigPath);
        Assert.Equal("HKCU", policy.SourceOf("ConfigPath"));

        Assert.Equal("CorpConfig", policy.ConfigName);
        Assert.Equal("HKLM", policy.SourceOf("ConfigName"));

        Assert.True(policy.LockLayout);
        Assert.Equal("HKLM", policy.SourceOf("LockLayout"));

        Assert.True(policy.LockContents);
        Assert.Equal("HKCU", policy.SourceOf("LockContents"));

        Assert.True(policy.DisableSettings);
        Assert.False(policy.DisableExit);
        Assert.False(policy.ReapplyConfigAtLogon);
        Assert.Null(policy.ForceStartWithWindows);
    }

    [Fact]
    public void Read_MissingKeys_ReturnsEmptyPolicy()
    {
        var policy = Policy.Read(Registry.CurrentUser, Registry.CurrentUser, _rootPath + @"\Missing");

        Assert.False(policy.Any);
        Assert.Null(policy.ConfigPath);
        Assert.Null(policy.ConfigName);
        Assert.Null(policy.LockLayout);
        Assert.Null(policy.LockContents);
        Assert.Null(policy.ForceStartWithWindows);
        Assert.False(policy.DisableSettings);
        Assert.False(policy.DisableExit);
    }
}
