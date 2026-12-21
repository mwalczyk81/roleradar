namespace RoleRadar.Tests.Contract.Identity;

internal static class UriTestExtensions
{
    /// <summary>The path of a redirect target, whether the host sent an absolute or a relative address (a cookie challenge sends an absolute one).</summary>
    public static string AbsolutePathOrSelf(this Uri location) =>
        location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString.Split('?')[0];
}
