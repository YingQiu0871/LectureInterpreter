using System.Text.RegularExpressions;

namespace LiveCaptionsTranslator.utils
{
    public record AudioDevice(string Id, string Name, bool IsDefault)
    {
        public override string ToString() => IsDefault ? $"{Name}（当前默认）" : Name;
    }

    // The members of NAudio's DataFlow that shared code uses, so it compiles against both implementations.
    public enum DataFlow
    {
        Render,
        Capture,
    }

    // Linux: PulseAudio / PipeWire through `pactl`. macOS: the output devices known to `say`.
    public static partial class AudioDevices
    {
        [GeneratedRegex(@"^\s*(\d+)\s+(.+?)\s*$")]
        private static partial Regex MacOutputLine();

        // English labels: `pactl` is asked with LC_ALL=C so a translated desktop still gives Name / Description.
        private static readonly Dictionary<string, string> PulseC = new()
        {
            ["LC_ALL"] = "C",
            ["LANG"] = "C",
        };

        public static async Task<List<AudioDevice>> ListAsync(DataFlow flow)
        {
            try
            {
                if (OperatingSystem.IsMacOS())
                    return flow == DataFlow.Capture ? new List<AudioDevice>() : await ListMacOutputs().ConfigureAwait(false);
                return await ListPulse(flow).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return new List<AudioDevice>();
            }
        }

        // The id of the default device; null if it cannot be told (macOS: `say` does not mark it).
        public static async Task<string?> DefaultIdAsync(DataFlow flow)
        {
            if (!OperatingSystem.IsLinux())
                return null;
            string command = flow == DataFlow.Capture ? "get-default-source" : "get-default-sink";
            return (await Exec.Run("pactl", new[] { command }, environment: PulseC).ConfigureAwait(false))?.Trim();
        }

        // `pactl list sinks` / `sources` give a Description a person can read. The short list only has the
        // internal name (`alsa_output.…`); that is kept as a fallback when the long list cannot be read.
        private static async Task<List<AudioDevice>> ListPulse(DataFlow flow)
        {
            bool capture = flow == DataFlow.Capture;
            string kind = capture ? "sources" : "sinks";
            string? defaultId = await DefaultIdAsync(flow).ConfigureAwait(false);

            string? verbose = await Exec.Run("pactl", new[] { "list", kind }, environment: PulseC).ConfigureAwait(false);
            if (verbose != null)
            {
                var parsed = ParsePulseVerbose(verbose, defaultId, capture);
                if (parsed.Count > 0)
                    return parsed;
            }

            string? text = await Exec.Run("pactl", new[] { "list", "short", kind }, environment: PulseC).ConfigureAwait(false);
            if (text == null)
                return new List<AudioDevice>();
            return ParsePulseShort(text, defaultId, capture);
        }

        // Blocks start with "Sink #N" or "Source #N". Name is the id `parec` uses; Description is shown.
        public static List<AudioDevice> ParsePulseVerbose(string text, string? defaultId, bool capture)
        {
            var result = new List<AudioDevice>();
            string? name = null;
            string? description = null;
            bool wanted = false;

            void Flush()
            {
                if (!wanted || string.IsNullOrEmpty(name))
                {
                    name = null;
                    description = null;
                    wanted = false;
                    return;
                }
                if (capture && name.EndsWith(".monitor", StringComparison.Ordinal))
                {
                    name = null;
                    description = null;
                    wanted = false;
                    return;
                }
                string shown = string.IsNullOrWhiteSpace(description) ? name : description.Trim();
                result.Add(new AudioDevice(name, shown, name == defaultId));
                name = null;
                description = null;
                wanted = false;
            }

            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("Sink #", StringComparison.Ordinal) ||
                    line.StartsWith("Source #", StringComparison.Ordinal))
                {
                    Flush();
                    wanted = capture
                        ? line.StartsWith("Source #", StringComparison.Ordinal)
                        : line.StartsWith("Sink #", StringComparison.Ordinal);
                    continue;
                }
                if (line.StartsWith("Name:", StringComparison.Ordinal))
                    name = line["Name:".Length..].Trim();
                else if (line.StartsWith("Description:", StringComparison.Ordinal))
                    description = line["Description:".Length..].Trim();
            }
            Flush();
            return result;
        }

        // `pactl list short sources`: index, name, driver, sample spec, state. Monitors of the outputs are the
        // sources named *.monitor: they carry what the computer plays.
        public static List<AudioDevice> ParsePulseShort(string text, string? defaultId, bool capture)
        {
            var result = new List<AudioDevice>();
            foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var fields = line.Split('\t');
                if (fields.Length < 2)
                    continue;
                string name = fields[1];
                if (capture && name.EndsWith(".monitor", StringComparison.Ordinal))
                    continue;
                result.Add(new AudioDevice(name, name, name == defaultId));
            }
            return result;
        }

        // `say -a '?'` prints "  73 MacBook Pro Speakers": a CoreAudio id that changes between sessions, then the
        // name. `say -a` also takes the name, so that is what is stored and passed.
        private static async Task<List<AudioDevice>> ListMacOutputs()
        {
            string? text = await Exec.Run("say", new[] { "-a", "?" }).ConfigureAwait(false);
            var result = new List<AudioDevice>();
            if (text == null)
                return result;
            foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var match = MacOutputLine().Match(line);
                if (match.Success)
                    result.Add(new AudioDevice(match.Groups[2].Value, match.Groups[2].Value, false));
            }
            return result;
        }
    }
}
