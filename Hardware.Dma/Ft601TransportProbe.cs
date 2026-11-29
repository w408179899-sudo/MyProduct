using System.Runtime.InteropServices;

namespace Hardware.Dma;

public static class Ft601TransportProbe
{
    private const int OpenByIndex = 0x10;
    public const int AlreadyOpen = 249;
    public const int LibraryUnavailable = 250;
    public const int HandleUnavailable = 251;
    public const int CloseFailed = 252;
    public const int InvalidEndpoint = 253;

    public static int OpenAndClose(DmaReadEndpoint endpoint)
    {
        try
        {
            var ports = ListDriverIndices();
            var requested = ports.SingleOrDefault(x => x.Index == endpoint.Index);
            if (requested is null)
                return HandleUnavailable;
            if (requested.Opened)
                return AlreadyOpen;
            var status = Native.FT_Create(new IntPtr(endpoint.Index), OpenByIndex, out var handle);
            if (handle == IntPtr.Zero)
                return status == 0 ? HandleUnavailable : checked((int)status);
            var closeStatus = Native.FT_Close(handle);
            if (status != 0)
                return checked((int)status);
            return closeStatus == 0 ? 0 : CloseFailed;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return LibraryUnavailable;
        }
        catch (IOException)
        {
            return HandleUnavailable;
        }
    }

    public static IReadOnlyList<Ft601DriverIndex> ListDriverIndices()
    {
        if (Native.FT_CreateDeviceInfoList(out var count) != 0 || count > 1024)
            throw new IOException("FTD3XX 无法枚举驱动读取编号。");
        var rows = new List<Ft601DriverIndex>();
        for (uint i = 0; i < count; ++i)
        {
            var serial = new byte[16];
            var description = new byte[32];
            var status = Native.FT_GetDeviceInfoDetail(i, out var flags, out var type, out _,
                out var location, serial, description, out _);
            if (status != 0)
                throw new IOException($"读取 FTD3XX 编号 {i} 的状态失败（{status}）。");
            var opened = (flags & 1) != 0;
            if (opened || type == 601)
                rows.Add(new Ft601DriverIndex((int)i, opened, location));
        }
        return rows;
    }

    private static class Native
    {
        [DllImport("FTD3XX.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
        internal static extern uint FT_Create(IntPtr index, uint flags, out IntPtr handle);

        [DllImport("FTD3XX.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
        internal static extern uint FT_Close(IntPtr handle);

        [DllImport("FTD3XX.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
        internal static extern uint FT_CreateDeviceInfoList(out uint count);

        [DllImport("FTD3XX.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
        internal static extern uint FT_GetDeviceInfoDetail(uint index, out uint flags, out uint type,
            out uint id, out uint location, [Out] byte[] serial, [Out] byte[] description, out IntPtr handle);
    }
}

public sealed record Ft601DriverIndex(int Index, bool Opened, uint LocationId);
