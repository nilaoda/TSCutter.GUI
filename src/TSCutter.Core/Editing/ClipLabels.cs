namespace TSCutter.Core.Editing;

public static class ClipLabels
{
    public const int MaximumNameLength = 120;
    public const int MaximumNotesLength = 2000;

    public static bool IsValid(string? name, string? notes, string? color) =>
        name is { Length: <= MaximumNameLength } && notes is { Length: <= MaximumNotesLength } &&
        color is "" or "blue" or "green" or "amber" or "red" or "purple";
}
