using System.Globalization;

namespace Otomo.Sandbox.Contracts;

/// <summary>
/// What one <see cref="ScreenInput"/> does on the display (spec 10 §5.3): lines for a long-running <c>xdotool -</c>
/// (<see cref="Script"/>) and text to type with its own <c>xdotool type</c> process (<see cref="TypeText"/>, passed as an
/// argument, never parsed).
/// </summary>
public sealed record ScreenCommand(IReadOnlyList<string> Script, string? TypeText = null);

/// <summary>
/// Turns screen input into xdotool commands. Script lines are built only from integers and key names out of fixed
/// tables, so no input can add commands of its own (xdotool scripts know <c>exec</c>). Shared by sandboxd (linked
/// source) and its tests.
/// </summary>
public static class ScreenInputCommands
{
    public const int MaxTextLength = 1000;

    /// <summary>Browser <c>KeyboardEvent.key</c> values → X keysyms; letters and digits map to themselves.</summary>
    private static readonly Dictionary<string, string> Keys = new(StringComparer.Ordinal)
    {
        ["Enter"] = "Return",
        ["Backspace"] = "BackSpace",
        ["Tab"] = "Tab",
        ["Escape"] = "Escape",
        ["Delete"] = "Delete",
        ["Insert"] = "Insert",
        ["Home"] = "Home",
        ["End"] = "End",
        ["PageUp"] = "Prior",
        ["PageDown"] = "Next",
        ["ArrowUp"] = "Up",
        ["ArrowDown"] = "Down",
        ["ArrowLeft"] = "Left",
        ["ArrowRight"] = "Right",
        ["Shift"] = "Shift_L",
        ["Control"] = "Control_L",
        ["Alt"] = "Alt_L",
        ["Meta"] = "Super_L",
        ["AltGraph"] = "ISO_Level3_Shift",
        ["CapsLock"] = "Caps_Lock",
        ["ContextMenu"] = "Menu",
        [" "] = "space",
        ["."] = "period",
        [","] = "comma",
        ["/"] = "slash",
        [";"] = "semicolon",
        ["'"] = "apostrophe",
        ["["] = "bracketleft",
        ["]"] = "bracketright",
        ["\\"] = "backslash",
        ["-"] = "minus",
        ["="] = "equal",
        ["`"] = "grave",
        ["!"] = "exclam",
        ["@"] = "at",
        ["#"] = "numbersign",
        ["$"] = "dollar",
        ["%"] = "percent",
        ["^"] = "asciicircum",
        ["&"] = "ampersand",
        ["*"] = "asterisk",
        ["("] = "parenleft",
        [")"] = "parenright",
        ["_"] = "underscore",
        ["+"] = "plus",
        ["{"] = "braceleft",
        ["}"] = "braceright",
        ["|"] = "bar",
        [":"] = "colon",
        ["\""] = "quotedbl",
        ["<"] = "less",
        [">"] = "greater",
        ["?"] = "question",
        ["~"] = "asciitilde",
    };

    /// <summary>The xdotool keysym of a browser key name, or null for keys the live view does not send.</summary>
    public static string? KeysymOf(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return null;
        }
        if (Keys.TryGetValue(key, out var sym))
        {
            return sym;
        }
        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]))
        {
            return key;
        }
        // F1 … F24
        return key.Length is 2 or 3 && key[0] == 'F' && int.TryParse(key.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 24
            ? "F" + n.ToString(CultureInfo.InvariantCulture)
            : null;
    }

    /// <summary>The commands for <paramref name="input"/> on a <paramref name="width"/>×<paramref name="height"/> screen; null drops it.</summary>
    public static ScreenCommand? Translate(ScreenInput input, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(input);
        switch (input.Type)
        {
            case "mouse":
                if (input.X is not { } fx || input.Y is not { } fy || !double.IsFinite(fx) || !double.IsFinite(fy))
                {
                    return null;
                }
                var x = (int)Math.Clamp(Math.Round(fx), 0, width - 1);
                var y = (int)Math.Clamp(Math.Round(fy), 0, height - 1);
                var move = string.Create(CultureInfo.InvariantCulture, $"mousemove {x} {y}");
                switch (input.Action)
                {
                    case "move":
                        return new ScreenCommand([move]);
                    case "down" or "up" when ButtonOf(input.Button) is { } button:
                        return new ScreenCommand([move, string.Create(CultureInfo.InvariantCulture, $"mouse{input.Action} {button}")]);
                    case "wheel" when input.DeltaY is { } dy && double.IsFinite(dy) && dy != 0:
                        var steps = (int)Math.Clamp(Math.Ceiling(Math.Abs(dy) / 100), 1, 10);
                        return new ScreenCommand([move, string.Create(CultureInfo.InvariantCulture, $"click --repeat {steps} {(dy < 0 ? 4 : 5)}")]);
                    default:
                        return null;
                }
            case "key" when input.Action is "down" or "up" && KeysymOf(input.Key) is { } keysym:
                return new ScreenCommand([$"key{input.Action} {keysym}"]);
            case "text" when input.Text is { Length: > 0 and <= MaxTextLength } text:
                var clean = new string([.. text.Where(c => !char.IsControl(c))]);
                return clean.Length == 0 ? null : new ScreenCommand([], clean);
            default:
                return null;
        }
    }

    /// <summary>Browser <c>MouseEvent.button</c> (0 left, 1 middle, 2 right) → X button.</summary>
    private static int? ButtonOf(int? button) => button switch
    {
        null or 0 => 1,
        1 => 2,
        2 => 3,
        _ => null,
    };
}
