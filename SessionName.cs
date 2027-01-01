namespace Ctv;

/// <summary>Validates names used for session-related files.</summary>
internal static class SessionName
{
    public static string Validate(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Session name cannot be empty.", nameof(name));

        if (name.Length > 100 || name != name.Trim() || name is "." or ".." ||
            name.Contains('/') || name.Contains('\\') || Path.IsPathRooted(name) ||
            name.Any(char.IsControl) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("Session name must be a single safe file name.", nameof(name));
        }

        return name;
    }
}
