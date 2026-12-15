namespace HNControl.Web.Services;

public sealed class InitialEmployeeAccess(string email, string password)
{
    private string? initialPassword = password;

    public string Email { get; } = email;
    public string? TakePassword() => Interlocked.Exchange(ref initialPassword, null);

    public static string CacheKey(string? adminId, string userId, string nonce) =>
        $"employee-initial-access:{adminId}:{userId}:{nonce}";
}
