using Wow.Core.Common;

namespace Wow.Application.Shell;

public interface IFolderLauncher
{
    OperationResult Open(string directory);
}
