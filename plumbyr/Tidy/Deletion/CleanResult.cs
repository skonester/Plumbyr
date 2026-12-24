namespace Tidy.Core.Deletion;

public sealed record CleanFailure(string Path, string Reason);

public sealed record CleanResult(long FreedBytes, IReadOnlyList<string> Removed, IReadOnlyList<CleanFailure> Failures);
