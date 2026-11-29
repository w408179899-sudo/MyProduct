using System.ComponentModel;
using System.Diagnostics;
using Wow.Application.Shell;
using Wow.Core.Common;

namespace Wow.Infrastructure.Shell;

internal sealed class WindowsFolderLauncher : IFolderLauncher
{
    public OperationResult Open(string directory)
    {
        try
        {
            var path = Directory.CreateDirectory(Path.GetFullPath(
                Environment.ExpandEnvironmentVariables(directory))).FullName;
            using var window = Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            return window is null ? OperationResult.Fail("无法打开文件资源管理器。") : OperationResult.Ok();
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return OperationResult.Fail("无法打开文件资源管理器：" + error.Message);
        }
    }
}
