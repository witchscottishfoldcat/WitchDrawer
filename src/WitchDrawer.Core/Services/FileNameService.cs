namespace WitchDrawer.Core.Services;

internal static class FileNameService
{
    private const int MaximumComponentLength = 255;

    public static string GetUniqueDestinationPath(string directory, string originalName, bool isDirectory,
        ISet<string>? reservedTargets = null)
    {
        Directory.CreateDirectory(directory);
        return AllocatePath(directory, originalName, isDirectory, reservedTargets, null);
    }

    internal sealed class Batch(string directory, ISet<string> reserved)
    {
        private readonly Dictionary<(string Name, bool Directory), int> _nextSuffix = new();

        internal string Allocate(string name, bool isDirectory)
        {
            if (string.IsNullOrEmpty(name)) throw new InvalidOperationException("A volume root cannot be imported.");
            return AllocatePath(directory, name, isDirectory, reserved, _nextSuffix);
        }
    }

    private static string AllocatePath(string directory, string originalName, bool isDirectory,
        ISet<string>? reservedTargets, Dictionary<(string, bool), int>? nextSuffix)
    {
        var candidate = Path.Combine(directory, originalName);
        if (!Exists(candidate) && (reservedTargets is null || reservedTargets.Add(PathSafety.GetComparisonPath(candidate))))
        {
            return candidate;
        }

        var name = isDirectory ? originalName : Path.GetFileNameWithoutExtension(originalName);
        var extension = isDirectory ? string.Empty : Path.GetExtension(originalName);

        var key = (originalName, isDirectory);
        for (var index = nextSuffix?.GetValueOrDefault(key, 1) ?? 1; index < 10_000; index++)
        {
            var suffix = $" ({index})";
            // NTFS limits each filename to 255 UTF-16 code units, independently
            // of long-path support. Reserve room for the changing conflict suffix.
            var boundedExtension = TruncateWithoutSplittingSurrogate(extension,
                Math.Max(0, MaximumComponentLength - suffix.Length - 1));
            var boundedName = TruncateWithoutSplittingSurrogate(name,
                MaximumComponentLength - suffix.Length - boundedExtension.Length);
            candidate = Path.Combine(directory, boundedName + suffix + boundedExtension);
            if (!Exists(candidate) && (reservedTargets is null || reservedTargets.Add(PathSafety.GetComparisonPath(candidate))))
            {
                if (nextSuffix is not null) nextSuffix[key] = index + 1;
                return candidate;
            }
        }

        throw new IOException($"Could not find a free file name for {originalName}.");
    }

    private static string TruncateWithoutSplittingSurrogate(string value, int maximumLength)
    {
        if (value.Length <= maximumLength) return value;
        var length = maximumLength;
        if (length > 0 && char.IsHighSurrogate(value[length - 1]) && char.IsLowSurrogate(value[length])) length--;
        return value[..length];
    }

    private static bool Exists(string path)
    {
        return File.Exists(path) || Directory.Exists(path);
    }
}

