using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Wow.Infrastructure.Paths;

namespace Wow.Tests;

internal static class NavigationSharedMapTests
{
    private const int WorkerCount = 10;
    private const string ReadCommand = "read";
    private sealed record Sample(string Layer, int Bytes, int Pages, int MinShared, string Digest);

    public static void ReadOnlyPages()
    {
        var path = Path.GetTempFileName();
        try
        {
            // Deliberately span both an unaligned first page and a partial last page.
            var bytes = RandomNumberGenerator.GetBytes(Environment.SystemPageSize * 32 + 29);
            File.WriteAllBytes(path, bytes);
            var sample = Run([path]).Single();
            if (sample.Pages != 33 || sample.Digest != Convert.ToHexString(SHA256.HashData(bytes.AsSpan(13))))
                throw new InvalidDataException("共享映射的页数或内容不符。");
        }
        finally
        {
            // Windows may briefly retain file sections after the last process signals exit.
            for (var attempt = 0; ; attempt++)
            {
                try { File.Delete(path); break; }
                catch (Exception e) when (attempt < 30 && e is IOException or UnauthorizedAccessException)
                { Thread.Sleep(50); }
            }
        }
    }

    internal static int Verify(string[] args)
    {
        try
        {
            if (args.Length != 5 && args is not [_, _, _, _, _, "--256mib"])
                throw new ArgumentException("--verify-navigation-sharing <zip-dir> <prepared-dir|--runtime> <map> <x> <z> [--256mib]");
            Run(args);
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
    }

    private static Sample[] Run(string[] args)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(NavigationSharedMapTests).Assembly.Location);
        start.ArgumentList.Add("--navigation-sharing-worker");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var workers = new List<Process>();
        try
        {
            for (var i = 0; i < WorkerCount; i++) workers.Add(Process.Start(start)!);
            // Two barriers keep every mapping resident until the slowest reader has sampled it.
            foreach (var worker in workers)
                if (Receive(worker) != "ready") throw new InvalidDataException("共享地图进程未就绪。");
            foreach (var worker in workers) worker.StandardInput.WriteLine(ReadCommand);
            var reports = workers.Select(worker => JsonSerializer.Deserialize<Sample[]>(Receive(worker))!).ToArray();
            foreach (var worker in workers) worker.StandardInput.Close();
            foreach (var worker in workers)
            {
                worker.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
                if (worker.ExitCode != 0) throw new InvalidOperationException($"共享地图进程退出码 {worker.ExitCode}");
            }
            foreach (var reference in reports[0])
            {
                var samples = reports.Select(r => r.Single(s => s.Layer == reference.Layer)).ToArray();
                if (samples.Any(s => s.Bytes != reference.Bytes || s.Digest != reference.Digest || s.Pages != reference.Pages))
                    throw new InvalidDataException($"{reference.Layer} 跨进程读取内容不一致。");
                var min = samples.Min(s => s.MinShared);
                Console.WriteLine($"workers={reports.Length} layer={reference.Layer} bytes={reference.Bytes} " +
                    $"pagesPerWorker={reference.Pages} privatePages=0 readOnly=true minShareCount={min} (3-bit maximum 7)");
                if (min < Math.Min(7, WorkerCount))
                    throw new InvalidDataException($"{reference.Layer} 共享页计数过低 {min}");
            }
            return reports[0];
        }
        finally
        {
            foreach (var worker in workers)
            {
                if (!worker.HasExited)
                {
                    worker.StandardInput.Close();
                    if (!worker.WaitForExit(1500)) { worker.Kill(); worker.WaitForExit(5000); }
                }
                worker.Dispose();
            }
        }

        string Receive(Process worker)
        {
            var line = worker.StandardOutput.ReadLineAsync().WaitAsync(timeout.Token).GetAwaiter().GetResult();
            if (line is null || line.StartsWith("error ", StringComparison.Ordinal))
                throw new InvalidDataException($"共享地图进程 {worker.Id} {line ?? "提前退出"}");
            return line;
        }
    }

    internal static int ReadWorker(string[] args)
    {
        try
        {
            if (args is [var path])
            {
                using var file = new SharedMapFile(path);
                return ReadSamples([("fixture", new SharedTile(file, 13, checked((int)file.Length - 13)))]);
            }
            using var archive = BundledNavigationArchive.Open(args[0]);
            using var cache = args[1] == "--runtime"
                ? NavigationMeshCache.ForRuntime(Wow.Infrastructure.Config.WowDataPaths.Current, AppContext.BaseDirectory, usePreparedMap: true)
                : new NavigationMeshCache(args[1], preparedOnly: true);
            var map = uint.Parse(args[2]);
            var x = int.Parse(args[3]);
            var z = int.Parse(args[4]);
            var slices = new List<(string Layer, SharedTile Tile)>();
            foreach (var layer in Enum.GetValues<SharedLayer>())
            {
                var tile = cache.SharedTileFor(archive, map, x, z, layer)
                    ?? throw new InvalidDataException($"共享地图缺少 {layer} {map}/{x}/{z}");
                if (cache.SharedTileFor(archive, map, x, z, layer, residentOnly: true) is not { } next ||
                    !ReferenceEquals(tile.Owner, next.Owner) ||
                    !Unsafe.AreSame(ref MemoryMarshal.GetReference(tile.Data), ref MemoryMarshal.GetReference(next.Data)))
                    throw new InvalidDataException($"{layer} 再次读取未复用同一映射。");
                slices.Add((layer.ToString(), tile));
            }
            if (cache.Statistics.Builds != 0 || cache.Statistics.Decodes != 0)
                throw new InvalidOperationException("共享静态区块访问触发私有网格解码或构建。");
            if (args is [_, _, _, _, _, "--256mib"])
                slices.Add(("256MiB", new SharedTile(slices[0].Tile.Owner, 0, 256 * 1024 * 1024)));
            return ReadSamples(slices);
        }
        catch (Exception error) { Console.WriteLine($"error {error.Message}"); return 1; }
    }

    private static int ReadSamples(List<(string Layer, SharedTile Tile)> slices)
    {
        var before = slices.Select(s => SHA256.HashData(s.Tile.Data)).ToArray();
        Console.WriteLine("ready");
        if (Console.ReadLine() != ReadCommand) return 1;
        var reports = slices.Select((s, i) => Inspect(s.Layer, s.Tile.Data, before[i])).ToArray();
        Console.WriteLine(JsonSerializer.Serialize(reports));
        Console.ReadLine();
        return 0;
    }

    private static Sample Inspect(string layer, ReadOnlySpan<byte> data, byte[] expected)
    {
        if (data.IsEmpty || !SHA256.HashData(data).AsSpan().SequenceEqual(expected))
            throw new InvalidDataException($"{layer} 为空或并发读取不一致。");
        // SharedTile owns an unmanaged, nonmoving mapping for this entire query.
        var address = Unsafe.ByteOffset(ref Unsafe.NullRef<byte>(), ref MemoryMarshal.GetReference(data));
        var page = Environment.SystemPageSize;
        var first = address - address % page;
        var pages = new Page[checked((int)((address - first + data.Length + page - 1) / page))];
        for (var i = 0; i < pages.Length; i++) pages[i].Address = first + i * page;
        // Each child inspects only its own pages via the current-process pseudo handle.
        if (!QueryWorkingSetEx(-1, pages, checked((uint)(pages.Length * Marshal.SizeOf<Page>()))))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        var minimum = 7;
        foreach (var item in pages)
        {
            var flags = item.Flags;
            if ((flags & 1) == 0 || (flags & (1u << 15)) == 0 || ((flags >> 4) & 0x7ff) != 2)
                throw new InvalidDataException($"{layer} 存在未驻留、私有或非只读页 flags=0x{flags:X}");
            minimum = Math.Min(minimum, (int)((flags >> 1) & 7));
        }
        return new(layer, data.Length, pages.Length, minimum, Convert.ToHexString(expected));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Page { internal nint Address; internal nuint Flags; }

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryWorkingSetEx(nint process, [In, Out] Page[] buffer, uint size);
}
