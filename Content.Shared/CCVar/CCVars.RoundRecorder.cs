using Robust.Shared.Configuration;

namespace Content.Shared.CCVar;

public sealed partial class CCVars
{
    /// <summary>
    ///     Whether to record how each round is going to a file. This only observes, and never changes the round.
    ///     Changing this takes effect from the next round.
    /// </summary>
    public static readonly CVarDef<bool> RoundRecorderEnabled =
        CVarDef.Create("round_recorder.enabled", false, CVar.SERVERONLY);

    /// <summary>
    ///     How many seconds to wait between samples.
    /// </summary>
    public static readonly CVarDef<float> RoundRecorderInterval =
        CVarDef.Create("round_recorder.interval", 30f, CVar.SERVERONLY);

    /// <summary>
    ///     Directory that round records are written to, relative to the server's user data directory.
    /// </summary>
    public static readonly CVarDef<string> RoundRecorderDirectory =
        CVarDef.Create("round_recorder.directory", "round_records", CVar.SERVERONLY);
}
