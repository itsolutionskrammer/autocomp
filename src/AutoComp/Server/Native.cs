using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace AutoComp.Server;

/// <summary>Win32 für die Dienst-Einrichtung (Passwort geht nie über eine Befehlszeile).</summary>
static class Native
{
    /// <summary>Windows erwartet lokale Konten als „.\Name“.</summary>
    static (string Domain, string User) Split(string account)
    {
        var i = account.IndexOf('\\');
        return i < 0 ? (".", account) : (account[..i].Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) ? "." : account[..i], account[(i + 1)..]);
    }

    static string ServiceAccount(string account) => Split(account) is var (d, u) ? $"{d}\\{u}" : account;

    // ---------- Anmeldung prüfen ----------

    /// <summary>null = Passwort stimmt (geprüft mit derselben Anmeldeart wie der Dienst), sonst Fehlermeldung.</summary>
    public static string? CheckLogon(string account, string password)
    {
        var (domain, user) = Split(account);
        if (LogonUser(user, domain, password, 5 /* LOGON32_LOGON_SERVICE */, 0, out var token)) { CloseHandle(token); return null; }
        return Marshal.GetLastWin32Error() switch
        {
            1326 => "Anmeldung fehlgeschlagen – Passwort falsch?",
            1385 => $"Das Konto {account} darf sich nicht als Dienst anmelden (Gruppenrichtlinie).",
            var e => "Anmeldung fehlgeschlagen: " + new Win32Exception(e).Message,
        };
    }

    // ---------- Recht „Als Dienst anmelden“ ----------

    public static void GrantServiceLogon(string account)
    {
        var sid = (SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier));
        var sidBytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(sidBytes, 0);
        var attrs = new LsaObjectAttributes { Length = Marshal.SizeOf<LsaObjectAttributes>() };
        Check(LsaNtStatusToWinError(LsaOpenPolicy(IntPtr.Zero, ref attrs, 0x810 /* LOOKUP_NAMES | CREATE_ACCOUNT */, out var policy)));
        var pin = GCHandle.Alloc(sidBytes, GCHandleType.Pinned);
        try
        {
            const string right = "SeServiceLogonRight";
            var s = new LsaUnicodeString { Length = (ushort)(right.Length * 2), MaximumLength = (ushort)(right.Length * 2 + 2), Buffer = right };
            Check(LsaNtStatusToWinError(LsaAddAccountRights(policy, pin.AddrOfPinnedObject(), [s], 1)));
        }
        finally
        {
            pin.Free();
            LsaClose(policy);
        }
    }

    // ---------- Dienst ----------

    public static void CreateOrUpdateService(string account, string password, string command)
    {
        const string display = "AutoComp Server";
        var scm = OpenSCManager(null, null, 0x0002 /* CREATE_SERVICE */ | 0x0001 /* CONNECT */);
        if (scm == IntPtr.Zero) throw new Win32Exception();
        try
        {
            var svc = OpenService(scm, ServerSetup.ServiceName, 0xF01FF /* ALL_ACCESS */);
            if (svc == IntPtr.Zero)
                svc = CreateService(scm, ServerSetup.ServiceName, display, 0xF01FF, 0x10 /* OWN_PROCESS */, 2 /* AUTO_START */, 1 /* ERROR_NORMAL */,
                    command, null, IntPtr.Zero, null, ServiceAccount(account), password);
            else if (!ChangeServiceConfig(svc, 0x10, 2, 1, command, null, IntPtr.Zero, null, ServiceAccount(account), password, display))
                throw new Win32Exception();
            if (svc == IntPtr.Zero) throw new Win32Exception();
            try
            {
                var desc = new ServiceDescription { Description = "Komprimiert Videos im Hintergrund, gesteuert über die AutoComp-Apps." };
                ChangeServiceConfig2(svc, 1, ref desc);
                // Verzögerter Autostart: Netzwerk (Freigaben der überwachten Ordner) ist dann da.
                var delayed = new DelayedAutoStart { Delayed = true };
                ChangeServiceConfig2(svc, 3, ref delayed);
                SetRestartOnFailure(svc);
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    /// <summary>Absturz oder Ende für ein Update → nach 30 s neu starten, immer wieder (Zähler nach einem Tag zurück).</summary>
    static void SetRestartOnFailure(IntPtr svc)
    {
        var actions = new ScAction[] { new(1, 30_000), new(1, 30_000), new(1, 60_000) }; // 1 = SC_ACTION_RESTART
        var pin = GCHandle.Alloc(actions, GCHandleType.Pinned);
        try
        {
            var fa = new ServiceFailureActions { ResetPeriod = 86_400, Actions = (uint)actions.Length, ActionsPtr = pin.AddrOfPinnedObject() };
            if (!ChangeServiceConfig2(svc, 2, ref fa)) throw new Win32Exception();
        }
        finally { pin.Free(); }
        var flag = new FailureActionsFlag { OnNonCrashFailures = true }; // auch bei Ende mit Fehlercode
        ChangeServiceConfig2(svc, 4, ref flag);
    }

    static void Check(int win32Error)
    {
        if (win32Error != 0) throw new Win32Exception(win32Error);
    }

    // ---------- P/Invoke ----------

    [StructLayout(LayoutKind.Sequential)] struct LsaObjectAttributes { public int Length; public IntPtr RootDirectory, ObjectName; public int Attributes; public IntPtr SecurityDescriptor, SecurityQualityOfService; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct LsaUnicodeString { public ushort Length, MaximumLength; public string Buffer; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct ServiceDescription { public string Description; }
    [StructLayout(LayoutKind.Sequential)] struct DelayedAutoStart { [MarshalAs(UnmanagedType.Bool)] public bool Delayed; }
    [StructLayout(LayoutKind.Sequential)] struct FailureActionsFlag { [MarshalAs(UnmanagedType.Bool)] public bool OnNonCrashFailures; }
    [StructLayout(LayoutKind.Sequential)] record struct ScAction(int Type, uint Delay);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ServiceFailureActions { public uint ResetPeriod; public string? RebootMsg, Command; public uint Actions; public IntPtr ActionsPtr; }

    [DllImport("advapi32.dll")] static extern uint LsaOpenPolicy(IntPtr systemName, ref LsaObjectAttributes attrs, uint access, out IntPtr policy);
    [DllImport("advapi32.dll")] static extern uint LsaAddAccountRights(IntPtr policy, IntPtr sid, LsaUnicodeString[] rights, uint count);
    [DllImport("advapi32.dll")] static extern int LsaNtStatusToWinError(uint status);
    [DllImport("advapi32.dll")] static extern uint LsaClose(IntPtr policy);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool LogonUser(string user, string domain, string password, int type, int provider, out IntPtr token);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr OpenSCManager(string? machine, string? db, uint access);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr OpenService(IntPtr scm, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateService(IntPtr scm, string name, string display, uint access, uint type, uint start, uint error, string path,
        string? group, IntPtr tag, string? deps, string account, string password);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool ChangeServiceConfig(IntPtr svc, uint type, uint start, uint error, string path, string? group, IntPtr tag, string? deps,
        string account, string password, string display);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool ChangeServiceConfig2(IntPtr svc, int level, ref ServiceDescription info);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool ChangeServiceConfig2(IntPtr svc, int level, ref DelayedAutoStart info);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool ChangeServiceConfig2(IntPtr svc, int level, ref FailureActionsFlag info);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool ChangeServiceConfig2(IntPtr svc, int level, ref ServiceFailureActions info);
    [DllImport("advapi32.dll")] static extern bool CloseServiceHandle(IntPtr h);
}
