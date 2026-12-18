namespace PhotoIdentity.Core;

public readonly record struct Sha256Digest
{
    public Sha256Digest(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        string normalised = value.Trim().ToLowerInvariant();
        if (normalised.Length != 64 || normalised.Any(character => !Uri.IsHexDigit(character)))
        {
            throw new ArgumentException("SHA-256 digest must contain exactly 64 hexadecimal characters.", nameof(value));
        }

        Value = normalised;
    }

    public string Value { get; }
    public override string ToString() => Value;
}
