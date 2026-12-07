using System.Collections;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BasaltDesk;

// Start suspended so even the HTTP and CUDA grandchildren are in our job before they can run.
internal sealed class ServiceJob : IDisposable
{
    private readonly SafeFileHandle job;
    private readonly string? profile;
    private ServiceJob(SafeFileHandle job, string? profile) { this.job = job; this.profile = profile; }

    internal static ServiceJob Start(ModelConfig config, bool lowMemory)
    {
        string engineDir = ModelConfig.EngineDir;
        string engine = Path.Combine(ModelConfig.Root, engineDir, "bin", "basalt.exe");
        if (!File.Exists(engine)) throw new FileNotFoundException(T("EngineNotFound"), engine);
        if (!File.Exists(config.ModelPath)) throw new FileNotFoundException(T("ModelNotFound"), config.ModelPath);
        var runtime = Directory.CreateDirectory(Path.Combine(ModelConfig.Root, "runtime")).FullName;
        Directory.CreateDirectory(Path.GetDirectoryName(ModelConfig.BootLog)!);
        string venv = Path.Combine(ModelConfig.Root, engineDir, ".venv");
        var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables()) env[(string)e.Key] = (string)e.Value!;
        env["VIRTUAL_ENV"] = venv;
        env["PATH"] = Path.Combine(venv, "Scripts") + ";" + env.GetValueOrDefault("PATH");
        env["PYTHONUTF8"] = "1";
        env["USERPROFILE"] = env["HOME"] = runtime;
        string block = string.Join('\0', env.Select(p => p.Key + "=" + p.Value)) + "\0\0";
        var handle = CreateJobObject(IntPtr.Zero, null);
        if (handle.IsInvalid) throw new Win32Exception();
        string? profile = null;
        try
        {
            profile = lowMemory ? config.CreateAdaptiveProfile() : null;
            // Both config names are generated locally. Capture errors even before the HTTP API exists.
            string command = @"cmd.exe /d /c " + engineDir + @"\bin\basalt.exe serve --config "
                + (profile == null ? ModelConfig.ConfigName : Path.GetFileName(profile)) + @" > logs\basalt-desktop-start.log 2>&1";
            var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = 0x2000 } }; // KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(handle, 9, ref limits, Marshal.SizeOf<ExtendedLimits>())) throw new Win32Exception();
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
            var environment = Marshal.StringToHGlobalUni(block);
            try
            {
                const uint suspendedNoWindowUnicode = 0x4 | 0x08000000 | 0x400;
                if (!CreateProcess(Path.Combine(Environment.SystemDirectory, "cmd.exe"), new StringBuilder(command),
                    IntPtr.Zero, IntPtr.Zero, false, suspendedNoWindowUnicode, environment, ModelConfig.Root,
                    ref startup, out var process)) throw new Win32Exception();
                using var child = new SafeFileHandle(process.Process, true);
                using var thread = new SafeFileHandle(process.Thread, true);
                if (!AssignProcessToJobObject(handle, child) || ResumeThread(thread) == uint.MaxValue)
                {
                    var reason = new Win32Exception();
                    TerminateProcess(child, 1);
                    throw reason;
                }
            }
            finally { Marshal.FreeHGlobal(environment); }
            return new ServiceJob(handle, profile);
        }
        catch { handle.Dispose(); if (profile != null) File.Delete(profile); throw; }
    }

    internal bool Alive
    {
        get
        {
            if (!QueryInformationJobObject(job, 1, out var info, Marshal.SizeOf<Accounting>(), IntPtr.Zero))
                throw new Win32Exception();
            return info.ActiveProcesses > 0;
        }
    }

    internal bool Contains(int pid)
    {
        using var p = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        return !p.IsInvalid && IsProcessInJob(p, job, out var inside) && inside;
    }

    internal async Task StopAsync()
    {
        if (!TerminateJobObject(job, 0)) throw new Win32Exception();
        for (int i = 0; i < 100 && Alive; i++) await Task.Delay(100);
        if (Alive) throw new IOException(T("StillExiting"));
    }
    public void Dispose()
    {
        job.Dispose();
        if (profile != null) File.Delete(profile);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Accounting
    { public long User, Kernel, PeriodUser, PeriodKernel; public uint Faults, TotalProcesses, ActiveProcesses, Terminated; }
    [StructLayout(LayoutKind.Sequential)] private struct BasicLimits
    {
        public long ProcessTime, JobTime; public uint Flags; public UIntPtr MinSet, MaxSet;
        public uint ActiveLimit; public UIntPtr Affinity; public uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimits
    {
        public BasicLimits Basic; public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }
    [StructLayout(LayoutKind.Sequential)] private struct StartupInfo
    {
        public int Size; public IntPtr Reserved, Desktop, Title; public uint X,Y,XSize,YSize,XChars,YChars,Fill,Flags;
        public ushort Show, ReservedSize; public IntPtr Reserved2, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo
    { public IntPtr Process, Thread; public uint Pid, Tid; }
    [DllImport("kernel32", SetLastError=true, CharSet=CharSet.Unicode)] private static extern SafeFileHandle CreateJobObject(IntPtr attr, string? name);
    [DllImport("kernel32", SetLastError=true)] private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits limits, int length);
    [DllImport("kernel32", SetLastError=true)] private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out Accounting info, int length, IntPtr returned);
    [DllImport("kernel32", SetLastError=true, CharSet=CharSet.Unicode)] private static extern bool CreateProcess(string app, StringBuilder command, IntPtr procAttr, IntPtr threadAttr, bool inherit, uint flags, IntPtr env, string cwd, ref StartupInfo si, out ProcessInfo pi);
    [DllImport("kernel32", SetLastError=true)] private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);
    [DllImport("kernel32", SetLastError=true)] private static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32", SetLastError=true)] private static extern bool TerminateProcess(SafeFileHandle process, uint code);
    [DllImport("kernel32", SetLastError=true)] private static extern bool TerminateJobObject(SafeFileHandle job, uint code);
    [DllImport("kernel32", SetLastError=true)] private static extern SafeFileHandle OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32", SetLastError=true)] private static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job, out bool inside);
}

internal static class LocalPort
{
    // Table rows are MIB_TCPROW_OWNER_PID / MIB_TCP6ROW_OWNER_PID. Ports are in network byte order.
    internal static int? Listener(Uri url)
    {
        bool v6 = url.HostNameType == UriHostNameType.IPv6;
        int family = v6 ? 23 : 2, rowSize = v6 ? 56 : 24, size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, 3, 0);
        var target = IPAddress.Parse(url.DnsSafeHost);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            var table = Marshal.AllocHGlobal(size);
            try
            {
                var result = GetExtendedTcpTable(table, ref size, false, family, 3, 0);
                if (result == 122) continue;
                if (result != 0) throw new Win32Exception((int)result);
                for (int i = 0; i < Marshal.ReadInt32(table); i++)
                {
                    var row = table + 4 + i * rowSize;
                    int portOffset = v6 ? 20 : 8;
                    int port = (Marshal.ReadByte(row, portOffset) << 8) | Marshal.ReadByte(row, portOffset + 1);
                    if (port != url.Port) continue;
                    var addressBytes = new byte[v6 ? 16 : 4];
                    Marshal.Copy(row + (v6 ? 0 : 4), addressBytes, 0, addressBytes.Length);
                    var addr = new IPAddress(addressBytes);
                    if (addr.Equals(target) || addr.Equals(v6 ? IPAddress.IPv6Any : IPAddress.Any))
                        return Marshal.ReadInt32(row, v6 ? 52 : 20);
                }
                return null;
            }
            finally { Marshal.FreeHGlobal(table); }
        }
        throw new IOException(T("CannotReadPort"));
    }
    [DllImport("iphlpapi", SetLastError=true)] private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int family, int tableClass, uint reserved);
}
