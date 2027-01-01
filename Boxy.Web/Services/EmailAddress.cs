namespace Boxy.Web.Services;

public static class EmailAddress
{
    /// <summary>A typo check, not validation: only sending to it proves an address works.</summary>
    public static bool IsPlausible(string email)
    {
        var at = email.IndexOf('@');
        return at > 0 && email.IndexOf('.', at) > at + 1 && !email.EndsWith('.');
    }
}
