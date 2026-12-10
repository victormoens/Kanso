using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32;

namespace Kanso.Core;

/// <summary>
/// Administrator policy, read-only from HKLM\SOFTWARE\Policies\Kanso with HKCU\SOFTWARE\Policies\Kanso
/// as a fallback. Each value is resolved independently: a value under HKLM always wins over the same value
/// under HKCU; a value that is absent from both leaves the user's own setting in charge.
/// </summary>
public sealed class Policy
{
    public const string KeyPath = @"SOFTWARE\Policies\Kanso";

    /// <summary>Every value Kanso understands, in display order.</summary>
    public static readonly string[] Names =
    {
        "ConfigPath", "ConfigName", "ReapplyConfigAtLogon", "LockLayout", "LockContents",
        "DisableSettings", "DisableExit", "ForceStartWithWindows",
    };

    readonly Dictionary<string, (object Data, string Source)> _values = new(StringComparer.OrdinalIgnoreCase);

    public static Policy Empty => new();

    /// <summary>Reads the real policy keys.</summary>
    public static Policy Load()
    {
        try { return Read(Registry.LocalMachine, Registry.CurrentUser, KeyPath); }
        catch { return Empty; }
    }

    /// <summary>Reads policy from the given roots (either may be null). Injectable for tests.</summary>
    public static Policy Read(RegistryKey? machineRoot, RegistryKey? userRoot, string subKey = KeyPath)
    {
        var p = new Policy();
        p.ReadFrom(userRoot, subKey, "HKCU");
        p.ReadFrom(machineRoot, subKey, "HKLM"); // HKLM overrides HKCU value by value
        return p;
    }

    void ReadFrom(RegistryKey? root, string subKey, string source)
    {
        if (root == null) return;
        try
        {
            using var key = root.OpenSubKey(subKey, false);
            if (key == null) return;
            foreach (var name in Names)
            {
                var v = key.GetValue(name, null, RegistryValueOptions.None);
                if (v != null) _values[name] = (v, source);
            }
        }
        catch { /* unreadable policy key: treat as absent */ }
    }

    // ---- Typed values ------------------------------------------------------------------------

    public string? ConfigPath
    {
        get
        {
            var s = Str("ConfigPath");
            return string.IsNullOrWhiteSpace(s) ? null : Environment.ExpandEnvironmentVariables(s.Trim());
        }
    }
    public string? ConfigName => Str("ConfigName") is { } s && s.Trim().Length > 0 ? s.Trim() : null;
    public bool ReapplyConfigAtLogon => Flag("ReapplyConfigAtLogon") == true;
    /// <summary>null = not set by policy (the user decides); true/false = enforced.</summary>
    public bool? LockLayout => Flag("LockLayout");
    public bool? LockContents => Flag("LockContents");
    public bool DisableSettings => Flag("DisableSettings") == true;
    public bool DisableExit => Flag("DisableExit") == true;
    public bool? ForceStartWithWindows => Flag("ForceStartWithWindows");

    public bool IsSet(string name) => _values.ContainsKey(name);
    public string? SourceOf(string name) => _values.TryGetValue(name, out var v) ? v.Source : null;
    public bool Any => _values.Count > 0;

    string? Str(string name) => _values.TryGetValue(name, out var v) ? Convert.ToString(v.Data) : null;

    bool? Flag(string name)
    {
        if (!_values.TryGetValue(name, out var v)) return null;
        switch (v.Data)
        {
            case int i: return i != 0;
            case long l: return l != 0;
            case string s:
                s = s.Trim();
                if (int.TryParse(s, out var n)) return n != 0;
                if (bool.TryParse(s, out var b)) return b;
                return null;
            default: return null;
        }
    }

    /// <summary>Effective values for display: (name, value text, source).</summary>
    public IEnumerable<(string Name, string Value, string Source)> Describe() =>
        Names.Select(n => _values.TryGetValue(n, out var v)
            ? (n, Convert.ToString(v.Data) ?? "", v.Source)
            : (n, "(not set)", ""));
}
