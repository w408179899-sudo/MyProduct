using Wow.Core.Common;

namespace Wow.Core.Licensing;

public interface IDeviceIdentityProvider
{
    OperationResult<string> GetDeviceHash();
}
