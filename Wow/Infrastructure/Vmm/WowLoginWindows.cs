using System.Drawing;
using System.Text;
using Vmmsharp;
using Wow.Application.Input;
using Wow.Core.Diagnostics;
using NativeVmm = Vmmsharp.Vmm;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Infrastructure.Vmm;

internal sealed record LoginWindow(uint Handle, uint Style, Rectangle Client, string Title)
{
    internal bool UsableTopLevel => (Style & 0x78000000) == 0x10000000 && !Client.IsEmpty;
}

internal sealed record LoginForeground(VmmProcess Process, VmmProcess.ProcessInfo Owner, uint ThreadId, ulong ThreadTeb, ulong ThreadInfo)
{
    internal bool Is(string image) => Owner.sName.Equals(image, StringComparison.OrdinalIgnoreCase);
}

internal readonly record struct DesktopSessionIdentity(uint SessionId, ulong Process, ulong Module);
internal readonly record struct LoginWindowTable(ulong Entries, int Count, ulong Mapping, ulong DesktopId, uint ThreadId);

internal readonly record struct DesktopProcessIdentity(uint Pid, ulong Process, ulong Peb)
{
    internal static DesktopProcessIdentity From(VmmProcess.ProcessInfo? info) =>
        info is { fValid: true, dwState: 0 } value ? new(value.dwPID, value.vaEPROCESS, value.vaPEB) : default;
}

internal sealed class WowLoginWindows(WowReadOnlyVmm vmm, IAppLogger logger)
{
    private const string ScreenSessionImage = "win32kbase.sys";
    private static readonly Guid ScreenSessionBuild = new("6f63f616-4996-847e-b668-b0098d184f4b");
    private static readonly Guid KernelBuild = new("63950d24-7362-0017-e1fc-214544590a77");
    private const uint ScreenSessionImageSize = 0x2D6000;
    private const uint KernelImageSize = 0x1045000;
    private const uint CodeViewRva = 0x226410;
    private const uint KernelCodeViewRva = 0x41210;
    private const uint ForegroundRva = 0x253BE0;
    private const uint ForegroundQueueRva = 0x24EC10;
    private const uint QueueActiveWindowOffset = 0x70;
    private const int WindowOwnerThreadOffset = 0x10;
    private const uint CursorRva = 0x251E10;
    private const uint ThreadClientIdOffset = 0x478;
    private const uint ThreadTebOffset = 0xF0;
    internal static readonly Rectangle DesktopBounds = new(0, 0, 1280, 720);
    private sealed record Session(VmmProcess Process, VmmProcess.ProcessInfo Identity, ulong Module);
    private Session? _session;

    internal DesktopSessionIdentity ReadIdentity()
    {
        var session = ReadSession();
        return new(session.Identity.dwSessionId, session.Identity.vaEPROCESS, session.Module);
    }

    internal LoginForeground? ReadForeground(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var session = ReadSession();
        var at = session.Module + ForegroundRva;
        var threadInfo = ReadPointer(session.Process, at);
        if (threadInfo < 0xFFFF000000000000) throw new IOException("目标桌面的前台线程尚未就绪。");
        var threadObject = ReadPointer(session.Process, threadInfo);
        if (threadObject < 0xFFFF000000000000) throw new IOException("目标桌面的前台线程对象无效。");
        var clientAt = threadObject + ThreadClientIdOffset;
        var client = Read(session.Process, clientAt, 16);
        var pid = ReadUInt64LittleEndian(client);
        var tid = ReadUInt64LittleEndian(client.AsSpan(8));
        if (pid is 0 or > uint.MaxValue || tid is 0 or > uint.MaxValue)
            throw new IOException("目标桌面的前台线程身份尚未就绪。");
        var process = vmm.GetProcessByPID((uint)pid);
        var owner = process.GetInfo();
        if (!owner.fValid || owner.dwState != 0 || owner.dwPID != pid || owner.dwSessionId != session.Identity.dwSessionId ||
            !IsLoginImage(owner.sName)) return null;
        var teb = ReadPointer(session.Process, threadObject + ThreadTebOffset);
        if (!UserPointer(teb) || ReadPointer(session.Process, at) != threadInfo ||
            ReadPointer(session.Process, threadInfo) != threadObject || !client.AsSpan().SequenceEqual(Read(session.Process, clientAt, 16)) ||
            ReadPointer(session.Process, threadObject + ThreadTebOffset) != teb || process.GetInfo().vaEPROCESS != owner.vaEPROCESS)
            throw new IOException("目标桌面的前台窗口发生变化。");
        return new(process, owner, (uint)tid, teb, threadInfo);
    }

    internal CursorSnapshot ReadCursor()
    {
        var session = ReadSession();
        var bytes = Read(session.Process, session.Module + CursorRva, 8);
        return new(new(ReadInt32LittleEndian(bytes), ReadInt32LittleEndian(bytes.AsSpan(4))), DesktopBounds);
    }

    internal byte[]? ReadLauncherHeader(LoginForeground foreground)
    {
        if (!foreground.Is("Battle.net.exe")) return null;
        var module = foreground.Process.GetModuleBase("Battle.net.exe");
        return module == 0 ? null : Read(foreground.Process, module, 0x400);
    }

    internal (DesktopProcessIdentity Game, DesktopProcessIdentity Explorer, int GameCount) ReadGameProcesses()
    {
        var active = vmm.Processes.Select(process => process.GetInfo()).Where(info => info.fValid && info.dwState == 0).ToArray();
        var games = active.Where(info => info.sName.Equals("Wow.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
        var explorer = DesktopProcessIdentity.From(active.FirstOrDefault(info =>
            info.sName.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)));
        if (games.Length == 0 && (explorer.Pid == 0 || vmm.Process("Wow.exe") is not null))
            throw new IOException("尚未核实目标 Windows 的活动进程。");
        return (DesktopProcessIdentity.From(games.Length == 1 ? games[0] : null), explorer, games.Length);
    }

    internal LoginWindow? ReadLauncherForegroundWindow(LoginForeground foreground, CancellationToken token) =>
        ReadVerifiedForegroundWindow(foreground, token, readTitles: true);

    internal LoginWindow? ReadVerifiedForegroundWindow(LoginForeground foreground, CancellationToken token, bool readTitles = false)
    {
        token.ThrowIfCancellationRequested();
        if (ReadActiveWindow(foreground) is not { } active) return null;
        var window = ReadWindows(foreground, token, readTitles, expectedHandle: active.Handle).SingleOrDefault();
        if (ReadActiveWindow(foreground) != active)
            throw new IOException("前台窗口在读取期间发生变化。");
        return window;
    }

    private (ulong Queue, ulong Window, uint Handle)? ReadActiveWindow(LoginForeground foreground)
    {
        var session = ReadSession();
        // The verified win32kbase build reads the active HWND from gpqForeground->spwndActive.
        var queue = ReadPointer(session.Process, session.Module + ForegroundQueueRva);
        if (queue == 0) return null;
        if (queue < 0xFFFF000000000000) throw new IOException("目标桌面的前台输入队列无效。");
        var window = ReadPointer(session.Process, queue + QueueActiveWindowOffset);
        if (window == 0) return null;
        if (window < 0xFFFF000000000000) throw new IOException("目标桌面的前台窗口对象无效。");
        var header = Read(session.Process, window, WindowOwnerThreadOffset + sizeof(ulong));
        var handle = ReadUInt64LittleEndian(header);
        if (handle is 0 or > uint.MaxValue ||
            ReadUInt64LittleEndian(header.AsSpan(WindowOwnerThreadOffset)) != foreground.ThreadInfo ||
            ReadPointer(session.Process, session.Module + ForegroundRva) != foreground.ThreadInfo)
            throw new IOException("目标桌面的前台窗口身份发生变化。");
        return (queue, window, (uint)handle);
    }

    internal IReadOnlyList<LoginWindow> ReadWindows(LoginForeground foreground, CancellationToken token, bool readTitles = true,
        uint? expectedHandle = null)
    {
        var session = ReadSession();
        var owner = foreground.Process;
        var publisher = owner;
        var sharedAddress = publisher.GetProcAddress("user32.dll", "gSharedInfo");
        if (sharedAddress == 0)
        {
            publisher = session.Process;
            sharedAddress = publisher.GetProcAddress("user32.dll", "gSharedInfo");
        }
        var user32 = publisher.MapModuleFromName("user32.dll");
        if (!UserPointer(sharedAddress) || user32.vaBase == 0 || sharedAddress < user32.vaBase ||
            sharedAddress - user32.vaBase + 24 > user32.cbImageSize)
            throw new IOException("目标 Windows 会话的窗口表尚未可读。");
        var shared = Read(publisher, sharedAddress, 24);
        var server = Pointer(shared);
        var entries = Pointer(shared.AsSpan(8));
        var serverHeader = Read(publisher, server, 16);
        var count = ReadUInt64LittleEndian(serverHeader.AsSpan(8));
        const int stride = 32;
        if (ReadInt32LittleEndian(shared.AsSpan(16)) != stride || count is 0 or > 65536)
            throw new InvalidOperationException("目标 Windows 的窗口表布局不受支持。");

        var thread = Read(owner, foreground.ThreadTeb + 0x820, 16);
        var desktop = Pointer(thread);
        var desktopId = ReadPointer(owner, desktop);
        var mapping = Pointer(thread.AsSpan(8));
        var windows = ReadWindowEntries(new(entries, (int)count, mapping, desktopId, foreground.ThreadId),
            (address, length) => Read(publisher, address, length), (address, length) => Read(owner, address, length),
            token, readTitles, expectedHandle);
        if (!shared.AsSpan().SequenceEqual(Read(publisher, sharedAddress, shared.Length)) ||
            !serverHeader.AsSpan().SequenceEqual(Read(publisher, server, serverHeader.Length)) ||
            !thread.AsSpan().SequenceEqual(Read(owner, foreground.ThreadTeb + 0x820, thread.Length)) ||
            owner.GetInfo().vaEPROCESS != foreground.Owner.vaEPROCESS)
            throw new IOException("目标 Windows 窗口所属的会话发生变化。");
        return windows;
    }

    internal static IReadOnlyList<LoginWindow> ReadWindowEntries(LoginWindowTable table,
        Func<ulong, int, byte[]> readEntries, Func<ulong, int, byte[]> readWindow,
        CancellationToken token, bool readTitles, uint? expectedHandle = null)
    {
        const int stride = 32;
        var windows = new List<LoginWindow>();
        var start = expectedHandle is { } active ? (int)(active & 0xFFFF) : 0;
        var end = expectedHandle.HasValue ? Math.Min(table.Count, start + 1) : table.Count;
        for (var first = start; first < end; first += 128)
        {
            token.ThrowIfCancellationRequested();
            var length = Math.Min(128, end - first);
            var block = readEntries(table.Entries + (uint)(first * stride), length * stride);
            for (var index = 0; index < length; index++)
            {
                var entry = block.AsSpan(index * stride, stride);
                if (entry[24] != 1 || (entry[25] & 1) != 0 || ReadUInt64LittleEndian(entry[8..]) != table.ThreadId ||
                    ReadUInt64LittleEndian(entry[16..]) != table.DesktopId) continue;
                var handle = (uint)(first + index) | ((uint)ReadUInt16LittleEndian(entry[26..]) << 16);
                if (expectedHandle.HasValue && handle != expectedHandle.Value) continue;
                var address = table.Mapping + ReadUInt64LittleEndian(entry);
                if (!UserPointer(address)) throw new IOException("目标窗口的映射地址无效。");
                var header = readWindow(address, 0x78);
                if (ReadUInt64LittleEndian(header) != handle) throw new IOException("目标窗口句柄在读取期间发生变化。");
                var style = ReadUInt32LittleEndian(header.AsSpan(0x1C));
                var client = ReadRectangle(header.AsSpan(0x68, 16));
                if ((style & 0x78000000) != 0x10000000 || client.IsEmpty) continue;
                var title = "";
                if (readTitles)
                {
                    var titleFields = readWindow(address + 0xB8, 16);
                    var titleBytes = ReadUInt16LittleEndian(titleFields);
                    if (titleBytes is > 0 and <= 240 && titleBytes % 2 == 0)
                        title = Encoding.Unicode.GetString(readWindow(table.Mapping + ReadUInt64LittleEndian(titleFields.AsSpan(8)), titleBytes));
                }
                if (!entry.SequenceEqual(readEntries(table.Entries + (uint)((first + index) * stride), stride)) ||
                    !header.AsSpan().SequenceEqual(readWindow(address, header.Length)))
                    throw new IOException("目标窗口在读取期间发生变化。");
                windows.Add(new(handle, style, client, title));
            }
        }
        return windows;
    }

    private Session ReadSession()
    {
        if (_session is { } current)
        {
            var info = current.Process.GetInfo();
            if (info.fValid && info.dwState == 0 && info.vaEPROCESS == current.Identity.vaEPROCESS &&
                info.vaPEB == current.Identity.vaPEB) return current;
            _session = null;
        }
        var explorer = vmm.Process("explorer.exe")?.GetInfo();
        if (explorer is not { fValid: true, dwState: 0 }) throw new IOException("目标 Windows 尚未进入桌面。");
        var sessions = vmm.Processes.Select(process => process.GetInfo()).Where(info => info.fValid && info.dwState == 0 &&
            info.dwSessionId == explorer.Value.dwSessionId && info.sName.Equals("winlogon.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (sessions.Length != 1) throw new IOException("无法确认目标的 Windows 桌面会话。");
        var owner = vmm.GetProcessByPID(sessions[0].dwPID | 0x80000000);
        var module = owner.MapModuleFromName(ScreenSessionImage);
        if (module.vaBase == 0) throw new IOException("目标 Windows 的桌面模块尚未就绪。");
        var kernel = owner.MapModuleFromName("ntoskrnl.exe");
        if (kernel.vaBase == 0) throw new IOException("目标 Windows 的内核模块尚未就绪。");
        VerifyDesktopBuild(logger, module, kernel,
            () => MatchesCodeView(owner, module.vaBase + CodeViewRva, ScreenSessionBuild, "win32kbase.pdb\0"u8),
            () => MatchesCodeView(owner, kernel.vaBase + KernelCodeViewRva, KernelBuild, "ntkrnlmp.pdb\0"u8),
            () => owner.MapModule(fExtendedInfo: true), () => vmm.GetConfig(NativeVmm.CONFIG_OPT_WIN_VERSION_BUILD));
        return _session = new(owner, sessions[0], module.vaBase);
    }

    internal static void VerifyDesktopBuild(IAppLogger log, VmmProcess.ModuleEntry desktop, VmmProcess.ModuleEntry kernel,
        Func<bool> desktopMatches, Func<bool> kernelMatches, Func<VmmProcess.ModuleEntry[]> readDetails, Func<ulong> readBuild)
    {
        var failed = desktop.cbImageSize != ScreenSessionImageSize ? "win32kbase.sys.imageSize"
            : kernel.cbImageSize != KernelImageSize ? "ntoskrnl.exe.imageSize"
            : !desktopMatches() ? "win32kbase.sys.codeView"
            : !kernelMatches() ? "ntoskrnl.exe.codeView" : null;
        if (failed is null) return;

        // Only collect extended metadata after rejection. Never use it to authorize a session.
        const string unknown = "unknown";
        var build = unknown;
        VmmProcess.ModuleEntry[] modules = [];
        try
        {
            var value = readBuild();
            if (value > 0) build = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception) { /* The original rejection must survive a failed diagnostic query. */ }
        try { modules = readDetails() ?? []; }
        catch (Exception) { /* The two original image sizes remain available. */ }
        var fields = new Dictionary<string, object?> { ["failedCheck"] = failed, ["windowsBuild"] = build };
        AddModule("win32kbase", desktop, ScreenSessionImageSize, ScreenSessionBuild);
        AddModule("ntoskrnl", kernel, KernelImageSize, KernelBuild);
        log.Warn("windows.desktop.version_mismatch", fields);
        throw new InvalidOperationException("目标 Windows 的桌面模块版本不受支持。");

        void AddModule(string key, VmmProcess.ModuleEntry original, uint size, Guid expected)
        {
            var module = Array.Find(modules, m => m.vaBase == original.vaBase && m.cbImageSize == original.cbImageSize);
            var info = module.VersionInfo;
            var debug = module.DebugInfo;
            fields[key + "ImageSize"] = $"0x{original.cbImageSize:X}";
            fields[key + "ExpectedImageSize"] = $"0x{size:X}";
            fields[key + "ExpectedCodeView"] = $"{expected:D}/1";
            fields[key + "FileVersion"] = info.fValid && Version.TryParse(info.sFileVersion?.Split(' ', 2)[0], out var version)
                ? version.ToString() : unknown;
            fields[key + "ProductVersion"] = info.fValid && Version.TryParse(info.sProductVersion, out var product)
                ? product.ToString() : unknown;
            fields[key + "CodeView"] = debug.fValid && Guid.TryParse(debug.sGuid, out var guid)
                ? $"{guid:D}/{debug.dwAge}" : unknown;
        }
    }

    private static bool MatchesCodeView(VmmProcess process, ulong address, Guid build, ReadOnlySpan<byte> name)
    {
        var identity = Read(process, address, 24 + name.Length);
        return identity.AsSpan(0, 4).SequenceEqual("RSDS"u8) && new Guid(identity.AsSpan(4, 16)) == build &&
            ReadUInt32LittleEndian(identity.AsSpan(20)) == 1 && identity.AsSpan(24).SequenceEqual(name);
    }

    private static bool IsLoginImage(string image) => image.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) ||
        image.Equals("Battle.net.exe", StringComparison.OrdinalIgnoreCase) || image.Equals("Wow.exe", StringComparison.OrdinalIgnoreCase);

    private static Rectangle ReadRectangle(ReadOnlySpan<byte> value)
    {
        var left = ReadInt32LittleEndian(value);
        var top = ReadInt32LittleEndian(value[4..]);
        var right = ReadInt32LittleEndian(value[8..]);
        var bottom = ReadInt32LittleEndian(value[12..]);
        return left < right && top < bottom ? Rectangle.FromLTRB(left, top, right, bottom) : Rectangle.Empty;
    }

    private static byte[] Read(VmmProcess process, ulong address, int length)
    {
        var bytes = process.MemRead(address, (uint)length, NativeVmm.FLAG_NOCACHE);
        return bytes?.Length == length ? bytes : throw new IOException($"目标窗口数据短读 0x{address:X}，{bytes?.Length ?? 0}/{length} 字节。");
    }

    private static ulong ReadPointer(VmmProcess process, ulong address) => ReadUInt64LittleEndian(Read(process, address, 8));
    private static bool UserPointer(ulong address) => WowSkillMemory.IsPointer(address);
    private static ulong Pointer(ReadOnlySpan<byte> value) => WowSkillMemory.Pointer(value);
}
