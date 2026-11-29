using Wow.Core.Common;

namespace Wow.Core.Licensing;

public interface ILicenseCredentialStore
{
    Task<OperationResult<LicenseCredential?>> LoadAsync(
        CancellationToken cancellationToken = default);

    Task<OperationResult> SaveAsync(
        LicenseCredential credential,
        CancellationToken cancellationToken = default);
}
