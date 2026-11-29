namespace Wow.Core.Licensing;

public interface ILicenseRuntimeGate
{
    bool IsAuthorized { get; }
}
