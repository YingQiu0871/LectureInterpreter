namespace LiveCaptionsTranslator.utils
{
    // A shortcut as the settings store it: modifiers plus one key, written as "Ctrl+Alt+S".
    public readonly struct HotkeyChord
    {
        public bool Control { get; }
        public bool Alt { get; }
        public bool Shift { get; }
        public bool Windows { get; }
        // Windows virtual-key code. Letters and digits are their ASCII values.
        public int Key { get; }

        public HotkeyChord(bool control, bool alt, bool shift, bool windows, int key)
        {
            Control = control;
            Alt = alt;
            Shift = shift;
            Windows = windows;
            Key = key;
        }

        public string Display
        {
            get
            {
                var parts = new List<string>(5);
                if (Control)
                    parts.Add("Ctrl");
                if (Alt)
                    parts.Add("Alt");
                if (Shift)
                    parts.Add("Shift");
                if (Windows)
                    parts.Add("Win");
                parts.Add(Hotkeys.KeyName(Key));
                return string.Join("+", parts);
            }
        }
    }

    public static class Hotkeys
    {
        public const string EndSectionDefault = "Ctrl+Alt+S";
        public const string ToggleSpeechDefault = "Ctrl+Alt+M";

        public static string Normalize(string? text, string fallback) =>
            TryParse(text, out var chord) ? chord.Display : fallback;

        public static bool TryParse(string? text, out HotkeyChord chord)
        {
            chord = default;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            bool control = false, alt = false, shift = false, windows = false;
            int key = 0;
            foreach (string raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string part = raw.ToUpperInvariant();
                switch (part)
                {
                    case "CTRL" or "CONTROL":
                        if (control) return false;
                        control = true;
                        break;
                    case "ALT":
                        if (alt) return false;
                        alt = true;
                        break;
                    case "SHIFT":
                        if (shift) return false;
                        shift = true;
                        break;
                    case "WIN" or "WINDOWS":
                        if (windows) return false;
                        windows = true;
                        break;
                    default:
                        if (key != 0 || !TryKey(part, out key))
                            return false;
                        break;
                }
            }

            if (key == 0)
                return false;
            // A letter or a digit on its own would steal typing. Function keys may stand alone.
            if (!control && !alt && !shift && !windows && !IsFunctionKey(key))
                return false;

            chord = new HotkeyChord(control, alt, shift, windows, key);
            return true;
        }

        public static string KeyName(int key)
        {
            if (key is >= 0x41 and <= 0x5A or >= 0x30 and <= 0x39)
                return ((char)key).ToString();
            if (IsFunctionKey(key))
                return "F" + (key - 0x6F);
            return key.ToString();
        }

        public static bool IsFunctionKey(int key) => key is >= 0x70 and <= 0x87;

        private static bool TryKey(string part, out int key)
        {
            key = 0;
            if (part.Length == 1)
            {
                char c = part[0];
                if (c is >= 'A' and <= 'Z' or >= '0' and <= '9')
                {
                    key = c;
                    return true;
                }
                return false;
            }
            if (part.Length >= 2 && part[0] == 'F' && int.TryParse(part[1..], out int n) && n is >= 1 and <= 24)
            {
                key = 0x6F + n;
                return true;
            }
            return false;
        }
    }
}
