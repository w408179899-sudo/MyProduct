using System.Drawing;
using System.Text;
using Vmmsharp;
using Wow.Application.Input;
using Wow.Core.Diagnostics;
using NativeVmm = Vmmsharp.Vmm;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Infrastructure.Vmm;

internal sealed record LoginWindow(uint Handle, uint Style, Rectangle Client, string? Title)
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
    internal static readonly Rectangle DesktopBounds = new(0, 0, 1280, 720);
    private sealed record Session(VmmProcess Process, VmmProcess.ProcessInfo Identity, ulong Module, SessionSymbolRvas Symbols, bool KnownThreadLayout);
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
        var at = session.Module + session.Symbols.Foreground;
        var threadInfo = ReadPointer(session.Process, at);
        if (threadInfo < 0xFFFF000000000000) throw new IOException("目标桌面的前台线程尚未就绪。");
        var threadObject = ReadPointer(session.Process, threadInfo);
        if (threadObject < 0xFFFF000000000000) throw new IOException("目标桌面的前台线程对象无效。");
        if (session.KnownThreadLayout)
            return ReadKnownThread(session, at, threadInfo, threadObject);
        LoginForeground? match = null;
        foreach (var process in vmm.Processes)
        {
            token.ThrowIfCancellationRequested();
            var owner = process.GetInfo();
            if (!owner.fValid || owner.dwState != 0 || owner.dwSessionId != session.Identity.dwSessionId ||
                !IsLoginImage(owner.sName)) continue;
            foreach (var thread in process.MapThread())
            {
                if (thread.vaETHREAD != threadObject || thread.dwPID != owner.dwPID || thread.ftExitTime != 0) continue;
                if (match is not null || thread.dwTID == 0 || !UserPointer(thread.vaTeb))
                    throw new IOException("目标桌面前台线程归属不明确。");
                match = new(process, owner, thread.dwTID, thread.vaTeb, threadInfo);
            }
        }
        if (ReadPointer(session.Process, at) != threadInfo || ReadPointer(session.Process, threadInfo) != threadObject ||
            match is not null && DesktopProcessIdentity.From(match.Process.GetInfo()) != DesktopProcessIdentity.From(match.Owner))
            throw new IOException("目标桌面的前台窗口发生变化。");
        return match;
    }

    internal static VmmProcess RequireProcess(VmmProcess? process) =>
        process ?? throw new IOException("桌面进程切换中，等待重新核实进程归属。");

    private LoginForeground? ReadKnownThread(Session session, ulong at, ulong threadInfo, ulong threadObject)
    {
        var clientAt = threadObject + 0x478;
        var client = Read(session.Process, clientAt, 16);
        var pid = ReadUInt64LittleEndian(client);
        var tid = ReadUInt64LittleEndian(client.AsSpan(8));
        if (pid is 0 or > uint.MaxValue || tid is 0 or > uint.MaxValue)
            throw new IOException("目标桌面的前台线程身份尚未就绪。");
        var process = RequireProcess(vmm.GetProcessByPID((uint)pid));
        var owner = process.GetInfo();
        if (!owner.fValid || owner.dwState != 0 || owner.dwPID != pid || owner.dwSessionId != session.Identity.dwSessionId ||
            !IsLoginImage(owner.sName)) return null;
        var teb = ReadPointer(session.Process, threadObject + 0xF0);
        if (!UserPointer(teb) || ReadPointer(session.Process, at) != threadInfo ||
            ReadPointer(session.Process, threadInfo) != threadObject || !client.AsSpan().SequenceEqual(Read(session.Process, clientAt, 16)) ||
            ReadPointer(session.Process, threadObject + 0xF0) != teb || process.GetInfo().vaEPROCESS != owner.vaEPROCESS)
            throw new IOException("目标桌面的前台窗口发生变化。");
        return new(process, owner, (uint)tid, teb, threadInfo);
    }

    internal CursorSnapshot ReadCursor()
    {
        var session = ReadSession();
        var bytes = Read(session.Process, session.Module + session.Symbols.Cursor, 8);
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
        var queue = ReadPointer(session.Process, session.Module + session.Symbols.Queue);
        if (queue == 0) return null;
        if (queue < 0xFFFF000000000000) throw new IOException("目标桌面的前台输入队列无效。");
        var window = ReadPointer(session.Process, queue + QueueActiveWindowOffset);
        if (window == 0) return null;
        if (window < 0xFFFF000000000000) throw new IOException("目标桌面的前台窗口对象无效。");
        var header = Read(session.Process, window, WindowOwnerThreadOffset + sizeof(ulong));
        var handle = ReadUInt64LittleEndian(header);
        if (handle is 0 or > uint.MaxValue ||
            ReadUInt64LittleEndian(header.AsSpan(WindowOwnerThreadOffset)) != foreground.ThreadInfo ||
            ReadPointer(session.Process, session.Module + session.Symbols.Foreground) != foreground.ThreadInfo)
            throw new IOException("目标桌面的前台窗口身份发生变化。");
        return (queue, window, (uint)handle);
    }

    internal IReadOnlyList<LoginWindow> ReadWindows(LoginForeground foreground, CancellationToken token, bool readTitles = true,
        uint? expectedHandle = null, bool desktopOnly = false)
    {
        var session = ReadSession();
        var owner = foreground.Process;
        // Only the shared table can come from another publisher in this Windows session.
        // The owner thread, desktop mapping and window itself always come from the foreground process.
        (VmmProcess, ulong, byte[]) ReadHeader(VmmProcess source)
        {
            var address = source.GetProcAddress("user32.dll", "gSharedInfo");
            var user32 = source.MapModuleFromName("user32.dll");
            if (!UserPointer(address) || user32.vaBase == 0 || address < user32.vaBase ||
                address - user32.vaBase + 24 > user32.cbImageSize)
                throw new IOException("目标 Windows 会话的窗口表尚未可读。");
            return (source, address, Read(source, address, 24));
        }
        (VmmProcess, ulong, byte[]) ReadSessionHeader(VmmProcess source)
        {
            try { return ReadHeader(source); }
            catch (IOException) when (source == session.Process)
            {
                var explorer = vmm.Process("explorer.exe");
                if (explorer?.GetInfo() is not { fValid: true, dwState: 0 } shell ||
                    shell.dwSessionId != session.Identity.dwSessionId || shell.dwPID == foreground.Owner.dwPID) throw;
                return ReadHeader(explorer);
            }
        }
        var (publisher, sharedAddress, shared) = ReadSharedTable(owner, session.Process, ReadSessionHeader);
        var publisherIdentity = DesktopProcessIdentity.From(publisher.GetInfo());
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
            token, readTitles, expectedHandle, desktopOnly);
        if (!shared.AsSpan().SequenceEqual(Read(publisher, sharedAddress, shared.Length)) ||
            !serverHeader.AsSpan().SequenceEqual(Read(publisher, server, serverHeader.Length)) ||
            !thread.AsSpan().SequenceEqual(Read(owner, foreground.ThreadTeb + 0x820, thread.Length)) ||
            publisherIdentity == default || DesktopProcessIdentity.From(publisher.GetInfo()) != publisherIdentity ||
            owner.GetInfo().vaEPROCESS != foreground.Owner.vaEPROCESS)
            throw new IOException("目标 Windows 窗口所属的会话发生变化。");
        return windows;
    }

    internal static TResult ReadSharedTable<TSource, TResult>(TSource owner, TSource session, Func<TSource, TResult> read)
    {
        try { return read(owner); }
        catch (IOException) { return read(session); }
    }

    internal static IReadOnlyList<LoginWindow> ReadWindowEntries(LoginWindowTable table,
        Func<ulong, int, byte[]> readEntries, Func<ulong, int, byte[]> readWindow,
        CancellationToken token, bool readTitles, uint? expectedHandle = null, bool desktopOnly = false)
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
                if (desktopOnly && (style != 0x96000000 || client != DesktopBounds)) continue;
                string? title = "";
                if (readTitles || desktopOnly)
                {
                    var titleFields = readWindow(address + 0xB8, 16);
                    var titleBytes = ReadUInt16LittleEndian(titleFields);
                    if (desktopOnly && titleBytes != 0 && titleBytes != "Program Manager".Length * 2) continue;
                    if (titleBytes is > 0 and <= 240 && titleBytes % 2 == 0)
                    {
                        var text = table.Mapping + ReadUInt64LittleEndian(titleFields.AsSpan(8));
                        if (!UserPointer(text)) throw new IOException("窗口标题地址无效。");
                        try { title = Encoding.Unicode.GetString(readWindow(text, titleBytes)); }
                        catch (IOException) when (expectedHandle.HasValue && titleBytes is 4 or 20)
                        {
                            if (!titleFields.AsSpan().SequenceEqual(readWindow(address + 0xB8, 16))) throw;
                            title = null;
                        }
                    }
                }
                if (desktopOnly && title is not ("" or "Program Manager")) continue;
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
        var owner = RequireProcess(vmm.GetProcessByPID(sessions[0].dwPID | 0x80000000));
        var module = owner.MapModuleFromName(ScreenSessionImage);
        if (module.vaBase == 0) throw new IOException("目标 Windows 的桌面模块尚未就绪。");
        var details = new Lazy<VmmProcess.ModuleEntry[]>(() => owner.MapModule(fExtendedInfo: true));
        VmmProcess.ModuleEntry Detail(VmmProcess.ModuleEntry image) => details.Value.FirstOrDefault(m =>
            m.vaBase == image.vaBase && m.cbImageSize == image.cbImageSize);
        var symbols = ResolveSymbols(owner, module, () => Detail(module));
        var kernel = owner.MapModuleFromName("ntoskrnl.exe");
        var knownThreads = kernel.vaBase != 0 && kernel.cbImageSize == 0x1045000 &&
            (MatchesCodeView(owner, kernel.vaBase + 0x41210, new Guid("63950d24-7362-0017-e1fc-214544590a77"), "ntkrnlmp.pdb\0"u8) ||
             Detail(kernel).DebugInfo is { fValid: true, dwAge: 1 } debug && Guid.TryParse(debug.sGuid, out var id) &&
                id == new Guid("91a0697c-bdf1-f6c1-b8d2-82e109e671e6"));
        var after = owner.MapModuleFromName(ScreenSessionImage);
        if (after.vaBase != module.vaBase || after.cbImageSize != module.cbImageSize ||
            owner.GetInfo() is not { fValid: true, dwState: 0 } currentOwner ||
            currentOwner.vaEPROCESS != sessions[0].vaEPROCESS || currentOwner.vaPEB != sessions[0].vaPEB ||
            currentOwner.dwSessionId != sessions[0].dwSessionId)
            throw new IOException("解析窗口符号期间桌面会话发生变化。");
        return _session = new(owner, sessions[0], module.vaBase, symbols, knownThreads);
    }

    internal static SessionSymbolRvas? OfflineSymbols(Guid id, uint age, uint size) =>
        age == 1 && size == 0x2D8000 && id == new Guid("72012522-5718-4899-4b73-ae5c3ad2407f")
            ? new(0x254C60, 0x252E30, 0x24FBE8) : null;

    private SessionSymbolRvas ResolveSymbols(VmmProcess owner, VmmProcess.ModuleEntry module, Func<VmmProcess.ModuleEntry> detail)
    {
        SessionSymbolRvas Report(string source, SessionSymbolRvas symbols)
        {
            logger.Info("windows.desktop.symbols", new Dictionary<string, object?>
            {
                ["source"] = source, ["imageSize"] = $"0x{module.cbImageSize:X}",
                ["foreground"] = $"0x{symbols.Foreground:X}", ["cursor"] = $"0x{symbols.Cursor:X}", ["queue"] = $"0x{symbols.Queue:X}"
            });
            return symbols;
        }

        try
        {
            var pdb = owner.Pdb(module.vaBase);
            if (TryResolveSymbols(module, name => pdb.SymbolAddress(name, out ulong address) ? address : 0) is { } resolved)
                return Report("vmm", resolved);
        }
        catch (VmmException) { /* Try the matching local cache when native PDB registration fails. */ }
        // The original verified layout remains usable offline without a symbol cache.
        if (module.cbImageSize == 0x2D6000)
        {
            if (MatchesCodeView(owner, module.vaBase + 0x226410, new Guid("6f63f616-4996-847e-b668-b0098d184f4b"), "win32kbase.pdb\0"u8))
                return Report("known", new(0x253BE0, 0x251E10, 0x24EC10));
        }

        var debug = detail().DebugInfo;
        if (!debug.fValid || !Guid.TryParse(debug.sGuid, out var guid) || guid == Guid.Empty || debug.dwAge == 0)
            throw new IOException("尚未取得当前桌面模块的符号标识。");
        if (OfflineSymbols(guid, debug.dwAge, module.cbImageSize) is { } offline)
            return Report("known", offline);
        return Report("cache", ReadCachedSymbols(guid, debug.dwAge, module.cbImageSize));
    }

    internal static SessionSymbolRvas ReadCachedSymbols(Guid guid, uint age, uint imageSize)
    {
        var identity = guid.ToString("N").ToUpperInvariant() + age.ToString("X");
        var file = new FileInfo(Path.Combine(AppContext.BaseDirectory, "Symbols", "win32kbase.pdb", identity, "win32kbase.pdb"));
        if (!file.Exists || file.Length > 64 * 1024 * 1024)
            throw new IOException($"桌面符号文件 win32kbase.pdb ({identity}) 缺失或过大，暂停桌面操作。若正在登录，请手动启动游戏并进入角色。");
        return CachedPdbSessionSymbols.Read(File.ReadAllBytes(file.FullName), guid, age, imageSize);
    }

    internal static SessionSymbolRvas? TryResolveSymbols(VmmProcess.ModuleEntry module, Func<string, ulong> lookup)
    {
        uint Offset(string name)
        {
            var address = lookup(name);
            return address > module.vaBase && address % 4 == 0 && address - module.vaBase <= module.cbImageSize - 8
                ? (uint)(address - module.vaBase) : 0;
        }
        if (module.vaBase == 0 || module.cbImageSize < 8) return null;
        var foreground = Offset("gptiForeground");
        var cursor = Offset("gptCursorAsync");
        var queue = Offset("gpqForeground");
        return foreground == 0 || cursor == 0 || queue == 0 || foreground == cursor || foreground == queue || cursor == queue
            ? null : new(foreground, cursor, queue);
    }

    private static bool MatchesCodeView(VmmProcess process, ulong address, Guid build, ReadOnlySpan<byte> name)
    {
        var identity = process.MemRead(address, (uint)(24 + name.Length), NativeVmm.FLAG_NOCACHE);
        if (identity?.Length != 24 + name.Length) return false;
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
