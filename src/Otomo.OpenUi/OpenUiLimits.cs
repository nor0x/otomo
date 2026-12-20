namespace Otomo.OpenUi;

/// <summary>Limits of OpenUI programs (spec 27 §4.4). <c>web/src/lib/openui/limits.ts</c> has the same values; a test compares them.</summary>
public static class OpenUiLimits
{
    /// <summary>UTF-8 bytes of one program.</summary>
    public const int ProgramBytes = 64 * 1024;
    public const int BlocksPerMessage = 8;
    public const int Statements = 2000;
    public const int RenderedNodes = 5000;
    public const int Depth = 32;
    public const int TableRows = 1000;
    /// <summary>Seconds; a shorter Query refresh is raised to this.</summary>
    public const int MinRefreshSeconds = 30;
    public const int ActionPayloadBytes = 32 * 1024;
    public const int ActionLabelChars = 200;
    public const int ActionMessageChars = 4000;
}
