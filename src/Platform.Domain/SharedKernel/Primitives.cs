namespace Platform.Domain.SharedKernel;

/// <summary>A business-rule violation. <see cref="Code"/> is stable and maps to an invariant id (e.g. "L03.PostedIsImmutable").</summary>
public sealed record DomainError(string Code, string Message);

public sealed class DomainException(DomainError error) : Exception($"{error.Code}: {error.Message}")
{
    public DomainError Error { get; } = error;
    public string Code => Error.Code;
}

public static class Guard
{
    public static void Against(bool condition, string code, string message)
    {
        if (condition) throw new DomainException(new DomainError(code, message));
    }

    public static string NotBlank(string? value, string code, string message)
    {
        Against(string.IsNullOrWhiteSpace(value), code, message);
        return value!.Trim();
    }

    public static DateTimeOffset Utc(DateTimeOffset value) => value.ToUniversalTime();

    /// <summary>Rejects default(UserId): a record struct's default skips its constructor validation.</summary>
    public static UserId Actor(UserId user)
    {
        Against(user.Value == Guid.Empty, "ID.Empty", "An acting user is required.");
        return user;
    }

    public static int ScaleOf(decimal value) => (decimal.GetBits(value)[3] >> 16) & 0xFF;

    /// <summary>True when the value has no significant digits beyond <paramref name="scale"/> decimals.</summary>
    public static bool FitsScale(decimal value, int scale) => decimal.Round(value, scale) == value;
}

public interface IDomainEvent
{
    DateTimeOffset OccurredAt { get; }
}

public abstract class Entity<TId> where TId : struct
{
    public TId Id { get; protected init; }
}

public abstract class AggregateRoot<TId> : Entity<TId> where TId : struct
{
    private readonly List<IDomainEvent> _events = [];

    /// <summary>Events raised since load. Published by the Application layer after the transaction commits.</summary>
    public IReadOnlyList<IDomainEvent> DomainEvents => _events.AsReadOnly();

    protected void Raise(IDomainEvent @event) => _events.Add(@event);

    public void ClearDomainEvents() => _events.Clear();
}
