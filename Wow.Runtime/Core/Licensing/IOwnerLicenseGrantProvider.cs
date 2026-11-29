using Wow.Core.Common;

namespace Wow.Core.Licensing;

public interface IOwnerLicenseGrantProvider
{
    Task<OperationResult<bool>> IsAuthorizedAsync(CancellationToken cancellationToken = default);
}
