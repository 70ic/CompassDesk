namespace CompassDesk.Contracts.Models;

public sealed record LanguageOption(string Code, string DisplayName, string FilePath)
{
    public override string ToString() => DisplayName;
}
