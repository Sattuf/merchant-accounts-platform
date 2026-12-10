namespace Platform.Application;

/// <summary>The requested resource does not exist or belongs to another merchant (same answer, by design).</summary>
public sealed class NotFoundException(string what) : Exception($"{what} was not found.")
{
    public string What { get; } = what;
}

/// <summary>Authentication failed. The message never says which part was wrong.</summary>
public sealed class AuthenticationFailedException(string code) : Exception("Authentication failed.")
{
    public string Code { get; } = code;
}
