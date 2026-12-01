using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Wow.Core.Localization;

namespace Wow.Infrastructure.Paths;

internal sealed class CascResourceException(string message, int nativeErrorCode) : IOException(message)
{
    public int NativeErrorCode { get; } = nativeErrorCode;
}

internal sealed class CascArchive : IWowNavigationArchive
{
    internal const int MaximumResourceSize = 128 * 1024 * 1024;
    private const string Library = "CascLib.dll";
    private const uint AllLocales = uint.MaxValue;
    private const uint ReadByFileIdWithChecks = 0x13;
    private IntPtr _handle;
    private readonly string _directory;
    private string? _cacheIdentity;

    public CascArchive(string directory)
    {
        _directory = directory;
        var localPath = Marshal.StringToHGlobalUni(directory);
        var product = IntPtr.Zero;
        var options = new OpenOptions
        {
            Size = (nuint)Marshal.SizeOf<OpenOptions>(), LocalPath = localPath, Locale = AllLocales
        };
        try
        {
            product = Marshal.StringToHGlobalUni(WowClientDirectory.Product);
            options.Product = product;
            if (!OpenStorage(IntPtr.Zero, ref options, false, out _handle))
                throw ReadError(UiText.Get("打开客户端地图档案"));
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new InvalidOperationException("缺少可用的 x64 CascLib.dll，无法打开客户端地图。", error);
        }
        finally
        {
            Marshal.FreeHGlobal(product);
            Marshal.FreeHGlobal(localPath);
        }
    }

    internal string CacheIdentity => _cacheIdentity ??= "casc-" +
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(_directory, ".build.info"))));

    public byte[] Read(uint fileId)
    {
        if (!OpenFile(_handle, (nint)fileId, AllLocales, ReadByFileIdWithChecks, out var file))
            throw ReadError(UiText.Format("读取地图资源 {0}", fileId));
        try
        {
            if (!GetFileSize(file, out var size)) throw ReadError(UiText.Format("获取地图资源 {0} 长度", fileId));
            if (size == 0 || size > MaximumResourceSize) throw new InvalidDataException(UiText.Format("地图资源 {0} 长度无效。", fileId));
            var data = GC.AllocateUninitializedArray<byte>((int)size);
            if (!ReadFile(file, data, (uint)size, out var read)) throw ReadError(UiText.Format("读取地图资源 {0}", fileId));
            if (read != size) throw new InvalidDataException(UiText.Format("地图资源 {0} 数据不完整。", fileId));
            return data;
        }
        finally { CloseFile(file); }
    }

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle != IntPtr.Zero) CloseStorage(handle);
    }

    private static CascResourceException ReadError(string action)
    {
        var error = Marshal.GetLastPInvokeError();
        return new(UiText.Format("{0}失败（CASC {1}）。", action, error), error);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenOptions
    {
        public nuint Size;
        public IntPtr LocalPath, Product, Region;
        public IntPtr ProgressCallback, ProgressState, ProductCallback, ProductState;
        public uint Locale, Flags;
        public IntPtr BuildKey, CdnHost;
    }

    [DllImport(Library, EntryPoint = "CascOpenStorageEx", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool OpenStorage(IntPtr directory, ref OpenOptions options, [MarshalAs(UnmanagedType.I1)] bool online, out IntPtr handle);

    [DllImport(Library, EntryPoint = "CascOpenFile", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool OpenFile(IntPtr storage, nint fileId, uint locale, uint flags, out IntPtr file);

    [DllImport(Library, EntryPoint = "CascGetFileSize64", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool GetFileSize(IntPtr file, out ulong size);

    [DllImport(Library, EntryPoint = "CascReadFile", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool ReadFile(IntPtr file, [Out] byte[] data, uint count, out uint read);

    [DllImport(Library, EntryPoint = "CascCloseFile", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CloseFile(IntPtr file);

    [DllImport(Library, EntryPoint = "CascCloseStorage", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CloseStorage(IntPtr storage);
}
