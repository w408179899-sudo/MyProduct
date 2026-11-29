using System.IO.Compression;

namespace Wow.Updater;

internal static class UpdatePackage
{
    internal static void Build(string runtime, string output, string version, string commit, string privateKey)
    {
        version = UpdateProtocol.ReadVersion(version).ToString();
        var input = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runtime));
        var product = ProductConfiguration.Load(input);
        var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        if (destination.Equals(input, StringComparison.OrdinalIgnoreCase) ||
            destination.StartsWith(input + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请选择独立于程序目录的发布目录。");
        var paths = Directory.EnumerateFiles(input).Concat(new[] { "runtimes" }
                .Select(name => UpdateStorage.Under(input, name))
                .Where(Directory.Exists)
                .SelectMany(path => Directory.EnumerateFiles(path, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                })))
            .Select(path => Path.GetRelativePath(input, path).Replace('\\', '/'))
            .Where(path => UpdateProtocol.IsRuntimePath(path, product))
            .Concat(product.RuntimeAssets)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (UpdateProtocol.RequiredFilesFor(product).Any(required => !paths.Contains(required, StringComparer.OrdinalIgnoreCase)))
            throw new InvalidDataException("打包目录缺少主程序文件。");
        foreach (var asset in product.RuntimeAssets)
            if (!File.Exists(UpdateStorage.Under(input, asset)))
                throw new InvalidDataException("打包目录缺少已配置的运行时资源：" + asset);
        if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
            throw new InvalidOperationException("发布目录需为空。");
        Directory.CreateDirectory(destination);
        var package = UpdateProtocol.PackageName(version, product);
        var bundle = UpdateStorage.Under(destination, package);
        var files = new List<UpdateFile>();
        using (var outputStream = new FileStream(bundle, FileMode.CreateNew))
        using (var archive = new ZipArchive(outputStream, ZipArchiveMode.Create))
        {
            foreach (var relative in paths)
            {
                var path = UpdateStorage.Under(input, relative);
                using var file = File.OpenRead(path);
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file));
                files.Add(new(relative, file.Length, hash));
                file.Position = 0;
                using var entry = archive.CreateEntry(relative).Open();
                file.CopyTo(entry);
            }
        }
        var manifest = new UpdateManifest(1, version, commit, package, new FileInfo(bundle).Length,
            UpdateProtocol.Digest(bundle), [.. files]);
        var document = UpdateProtocol.Sign(manifest, File.ReadAllText(privateKey), product);
        UpdateStorage.Write(UpdateStorage.Under(destination, UpdateProtocol.ManifestName), document);
    }

    internal static void Extract(string bundle, string payload, UpdateManifest manifest, CancellationToken token)
    {
        var files = manifest.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        using var archive = ZipFile.OpenRead(bundle);
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (!files.Remove(entry.FullName, out var file) || entry.Length != file.Size)
                throw new InvalidDataException("更新包包含未登记、重复或大小异常的文件。");
            var path = UpdateStorage.Under(payload, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var input = entry.Open())
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            {
                var buffer = new byte[64 * 1024];
                long remaining = file.Size;
                int read;
                while ((read = input.Read(buffer)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    remaining -= read;
                    if (remaining < 0)
                        throw new InvalidDataException("更新包文件超出登记大小。");
                    output.Write(buffer, 0, read);
                }
            }
            UpdateProtocol.VerifyFile(path, file.Size, file.Sha256);
        }
        if (files.Count != 0)
            throw new InvalidDataException("更新包缺少清单中的文件。");
    }
}
