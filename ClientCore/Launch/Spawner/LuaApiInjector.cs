#nullable enable

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

using Rampastring.Tools;

namespace ClientCore.Launch.Spawner;

/// <summary>
/// Loads LuaAPI.dll into the spawned game process (Yuri's Echo integration).
/// LuaAPI has no Syringe handshake, so the spawner launch does not inject it;
/// a plain remote LoadLibrary from a bootstrap thread in DllMain is enough.
/// Ported from Yuri's Echo's LuaApiInjector; a no-op when LuaAPI.dll is absent
/// (stock CnCNet installs) or on non-Windows platforms.
/// </summary>
public static class LuaApiInjector
{
    private const uint ProcessAllAccess = 0x1F0FFF;
    private const uint MemCommitReserve = 0x3000;
    private const uint MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04;
    private const uint ListModules32Bit = 0x01;

    private static uint? _loadLibraryRva;

    /// <summary>
    /// Queues injection of LuaAPI.dll from the game root into the game process
    /// started at or after <paramref name="sinceUtc"/> (gamemd-spawn, falling
    /// back to gamemd). Returns immediately; progress is logged.
    /// </summary>
    public static void QueueInjection(DateTime sinceUtc)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return;

        var dllPath = SafePath.CombineFilePath(ProgramConstants.GamePath, "LuaAPI.dll");
        if (!File.Exists(dllPath))
            return;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            Logger.Log("LuaAPI: waiting for the spawned game process to inject " + dllPath);
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                var pid = FindGameProcess("gamemd-spawn", sinceUtc) ?? FindGameProcess("gamemd", sinceUtc);
                if (pid is int id)
                {
                    Thread.Sleep(150); // let the process finish its loader work
                    Logger.Log($"LuaAPI: game process pid={id} found, injecting");
                    var (ok, reason) = Inject(id, dllPath);
                    Logger.Log(ok
                        ? "LuaAPI: LuaAPI.dll loaded into the game process"
                        : $"LuaAPI: injection into pid {id} failed: {reason}");
                    return;
                }
                Thread.Sleep(120);
            }
            Logger.Log("LuaAPI: game process did not start within 30 s, nothing injected");
        });
    }

    private static int? FindGameProcess(string processName, DateTime sinceUtc)
    {
        Process[] all;
        try { all = Process.GetProcessesByName(processName); }
        catch { return null; }

        int? result = null;
        DateTime newest = DateTime.MinValue;
        foreach (var p in all)
        {
            try
            {
                var started = p.StartTime.ToUniversalTime();
                if (started >= sinceUtc.AddSeconds(-3) && started > newest)
                {
                    newest = started;
                    result = p.Id;
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
        return result;
    }

    private static (bool ok, string? reason) Inject(int pid, string dllPath)
    {
        var proc = OpenProcess(ProcessAllAccess, false, pid);
        if (proc == IntPtr.Zero) return (false, $"OpenProcess failed (error {Marshal.GetLastWin32Error()})");

        try
        {
            var loadLibrary = ResolveLoadLibraryW(proc, pid);
            if (loadLibrary == IntPtr.Zero) return (false, "LoadLibraryW could not be resolved in the target process");

            var bytes = Encoding.Unicode.GetBytes(dllPath + "\0");
            var mem = VirtualAllocEx(proc, IntPtr.Zero, (UIntPtr)bytes.Length, MemCommitReserve, PageReadWrite);
            if (mem == IntPtr.Zero) return (false, $"VirtualAllocEx failed (error {Marshal.GetLastWin32Error()})");

            try
            {
                if (!WriteProcessMemory(proc, mem, bytes, (UIntPtr)bytes.Length, out _))
                    return (false, $"WriteProcessMemory failed (error {Marshal.GetLastWin32Error()})");

                var thread = CreateRemoteThread(proc, IntPtr.Zero, UIntPtr.Zero, loadLibrary, mem, 0, out _);
                if (thread == IntPtr.Zero) return (false, $"CreateRemoteThread failed (error {Marshal.GetLastWin32Error()})");

                try
                {
                    if (WaitForSingleObject(thread, 15000) != 0) return (false, "the remote thread did not finish in 15 s");
                    if (!GetExitCodeThread(thread, out var exit)) return (false, "GetExitCodeThread failed");
                    if (exit == 0) return (false, "LoadLibraryW returned 0 in the target process");
                    return (true, null);
                }
                finally { CloseHandle(thread); }
            }
            finally { VirtualFreeEx(proc, mem, UIntPtr.Zero, MemRelease); }
        }
        finally { CloseHandle(proc); }
    }

    private static IntPtr ResolveLoadLibraryW(IntPtr proc, int pid)
    {
        // 32-bit client on a 32-bit game: our own kernel32 address is valid in the target.
        if (IntPtr.Size == 4)
        {
            var own = GetModuleHandle("kernel32.dll");
            return own == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(own, "LoadLibraryW");
        }

        // 64-bit client: use the WOW64 kernel32 mapped inside the 32-bit game.
        var kernel32 = FindWow64Module(proc, "kernel32.dll");
        if (kernel32 == IntPtr.Zero)
            kernel32 = FindModuleToolhelp32(pid, "kernel32.dll");
        if (kernel32 == IntPtr.Zero) return IntPtr.Zero;

        _loadLibraryRva ??= ExportRva(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "kernel32.dll"),
            "LoadLibraryW");
        return (IntPtr)(kernel32.ToInt64() + _loadLibraryRva.Value);
    }

    private static IntPtr FindWow64Module(IntPtr proc, string moduleName)
    {
        var modules = new IntPtr[1024];
        if (!EnumProcessModulesEx(proc, modules, (uint)(modules.Length * IntPtr.Size), out var needed, ListModules32Bit))
            return IntPtr.Zero;

        var count = (int)(needed / (uint)IntPtr.Size);
        if (count > modules.Length) count = modules.Length;

        var name = new StringBuilder(260);
        for (var i = 0; i < count; i++)
        {
            name.Clear();
            if (GetModuleBaseNameW(proc, modules[i], name, (uint)name.Capacity) == 0) continue;
            if (name.ToString().Equals(moduleName, StringComparison.OrdinalIgnoreCase)) return modules[i];
        }
        return IntPtr.Zero;
    }

    private const uint Th32csSnapModule = 0x00000008;
    private const uint Th32csSnapModule32 = 0x00000010;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MODULEENTRY32W
    {
        public uint dwSize;
        public uint th32ModuleID;
        public uint th32ProcessID;
        public uint GlblcntUsage;
        public uint ProccntUsage;
        public IntPtr modBaseAddr;
        public uint modBaseSize;
        public IntPtr hModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExePath;
    }

    private static IntPtr FindModuleToolhelp32(int pid, string moduleName)
    {
        var snap = CreateToolhelp32Snapshot(Th32csSnapModule | Th32csSnapModule32, (uint)pid);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
        {
            Logger.Log($"LuaAPI: Toolhelp32 snapshot failed (pid {pid}, error {Marshal.GetLastWin32Error()})");
            return IntPtr.Zero;
        }

        try
        {
            var entry = new MODULEENTRY32W { dwSize = (uint)Marshal.SizeOf<MODULEENTRY32W>() };
            if (!Module32FirstW(snap, ref entry)) return IntPtr.Zero;
            do
            {
                var name = entry.szModule;
                if (!string.IsNullOrEmpty(name) &&
                    name.Equals(moduleName, StringComparison.OrdinalIgnoreCase))
                    return entry.modBaseAddr;
            }
            while (Module32NextW(snap, ref entry));
        }
        finally { CloseHandle(snap); }
        return IntPtr.Zero;
    }

    // BitConverter is banned in this codebase (BannedSymbols.txt); PE structures are little-endian.
    private static int ReadInt32(byte[] buffer, int offset) =>
        BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset));

    private static ushort ReadUInt16(byte[] buffer, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset));

    private static uint ExportRva(string pePath, string exportName)
    {
        var image = File.ReadAllBytes(pePath);
        var pe = ReadInt32(image, 0x3C);
        var optional = pe + 24;
        var magic = ReadUInt16(image, optional);
        var dataDir = optional + (magic == 0x20B ? 112 : 96);
        var exportRva = ReadInt32(image, dataDir);
        if (exportRva == 0) throw new InvalidDataException("no exports in " + pePath);

        var export = RvaToOffset(image, pe, exportRva);
        var nameCount = ReadInt32(image, export + 24);
        var namesRva = ReadInt32(image, export + 32);
        var ordinalsRva = ReadInt32(image, export + 36);
        var functionsRva = ReadInt32(image, export + 28);

        for (var i = 0; i < nameCount; i++)
        {
            var nameRva = ReadInt32(image, RvaToOffset(image, pe, namesRva) + i * 4);
            var nameOffset = RvaToOffset(image, pe, nameRva);
            var end = nameOffset;
            while (image[end] != 0) end++;
            if (Encoding.ASCII.GetString(image, nameOffset, end - nameOffset) != exportName) continue;

            var ordinal = ReadUInt16(image, RvaToOffset(image, pe, ordinalsRva) + i * 2);
            return (uint)ReadInt32(image, RvaToOffset(image, pe, functionsRva) + ordinal * 4);
        }
        throw new InvalidDataException("export not found: " + exportName);
    }

    private static int RvaToOffset(byte[] image, int pe, int rva)
    {
        var sections = ReadUInt16(image, pe + 6);
        var optionalSize = ReadUInt16(image, pe + 20);
        var section = pe + 24 + optionalSize;

        for (var i = 0; i < sections; i++)
        {
            var header = section + i * 40;
            var virtualAddress = ReadInt32(image, header + 12);
            var virtualSize = ReadInt32(image, header + 8);
            var rawSize = ReadInt32(image, header + 16);
            var rawOffset = ReadInt32(image, header + 20);
            var span = Math.Max(virtualSize, rawSize);
            if (rva >= virtualAddress && rva < virtualAddress + span)
                return rawOffset + (rva - virtualAddress);
        }
        throw new InvalidDataException("rva is not mapped: " + rva);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, UIntPtr size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(IntPtr process, IntPtr address, UIntPtr size, uint freeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] buffer, UIntPtr size, out UIntPtr written);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateRemoteThread(IntPtr process, IntPtr attributes, UIntPtr stackSize, IntPtr startAddress, IntPtr parameter, uint flags, out uint threadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeThread(IntPtr thread, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string procName);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EnumProcessModulesEx(IntPtr process, [Out] IntPtr[] modules, uint size, out uint needed, uint filter);

    [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetModuleBaseNameW(IntPtr process, IntPtr module, StringBuilder name, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Module32FirstW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Module32NextW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);
}
