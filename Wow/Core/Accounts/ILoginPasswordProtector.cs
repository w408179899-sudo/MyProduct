namespace Wow.Core.Accounts;

internal interface ILoginPasswordProtector
{
    string Protect(string password);
    string Unprotect(string protectedPassword);
}
