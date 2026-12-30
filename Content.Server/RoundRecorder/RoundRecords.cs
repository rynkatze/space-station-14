namespace Content.Server.RoundRecorder;

// These types define the layout of a round record. Each one is written as a single line of JSON.
// They hold raw measurements, never scores, so that recorded rounds stay useful when the scoring changes.
//
// They must not hold usernames, character names, or anything else that identifies a player,
// because records are also embedded in replays, which servers may publish.
//
// Increase RoundRecorderSystem.SchemaVersion when a field is removed, or its meaning changes.

/// <summary>
/// First line of a record.
/// </summary>
public sealed record RoundStartRecord
{
    public string Type => "start";
    public required int Schema { get; init; }
    public required int RoundId { get; init; }
    public required DateTime StartedAt { get; init; }
    public required string? Map { get; init; }
    public required string? Preset { get; init; }
    public required float IntervalSeconds { get; init; }
    public required int Players { get; init; }
}

/// <summary>
/// Last line of a record. It is missing if the server stopped before the round ended.
/// </summary>
public sealed record RoundEndRecord
{
    public string Type => "end";
    public required double Time { get; init; }
    public required int Players { get; init; }
}

/// <summary>
/// A game rule was added, started or ended. All station events and antagonists are game rules.
/// </summary>
public sealed record RuleRecord
{
    public string Type => "rule";
    public required double Time { get; init; }

    /// <summary>
    /// "added", "started" or "ended".
    /// </summary>
    public required string Stage { get; init; }
    public required string? Rule { get; init; }
}

/// <summary>
/// The evacuation shuttle was called or recalled.
/// </summary>
public sealed record EvacRecord
{
    public string Type => "evac";
    public required double Time { get; init; }

    /// <summary>
    /// "called" or "recalled".
    /// </summary>
    public required string Stage { get; init; }

    /// <summary>
    /// "console" if the crew did it, "command" if an admin did it in game, or "other" for game rules, automatic calls
    /// and the server console. <see cref="Announcement"/> tells those apart.
    /// </summary>
    public required string Source { get; init; }
    public string? Announcement { get; init; }
    public double? ArrivesInSeconds { get; init; }
}

/// <summary>
/// The state of the round at one moment.
/// </summary>
public sealed record SampleRecord
{
    public string Type => "sample";
    public required double Time { get; init; }
    public required PlayerSample Players { get; init; }
    public required CrewSample Crew { get; init; }
    public required SiliconSample Silicons { get; init; }
    public required StationSample Station { get; init; }
    public required ThreatSample Threats { get; init; }
    public required List<AntagSample> Antags { get; init; }
}

public sealed record PlayerSample
{
    /// <summary>
    /// Players in the game, including ghosts, but not players in the lobby.
    /// </summary>
    public int InGame { get; set; }
    public int Ghosts { get; set; }
    public int OpenGhostRoles { get; set; }
}

/// <summary>
/// Everyone who joined as station crew, including those who are also antagonists.
/// </summary>
public sealed record CrewSample
{
    public int Total { get; set; }

    /// <summary>
    /// Alive, including those in critical condition.
    /// </summary>
    public int Alive { get; set; }
    public int Critical { get; set; }

    /// <summary>
    /// Alive and not critical, but at least halfway there.
    /// </summary>
    public int BadlyHurt { get; set; }

    /// <summary>
    /// Dead, but could still be brought back.
    /// </summary>
    public int DeadRevivable { get; set; }

    /// <summary>
    /// Rotten, zombified, destroyed, made into a borg or xenoborg, or otherwise gone for good.
    /// </summary>
    public int DeadUnrevivable { get; set; }

    /// <summary>
    /// Players who left a living body behind, by going into cryosleep or by ghosting.
    /// They only count towards <see cref="Total"/>. Many of these may be a sign of a boring round.
    /// </summary>
    public int Left { get; set; }
    public int AliveOffStation { get; set; }
    public int DeadOffStation { get; set; }

    /// <summary>
    /// Running total of crew deaths this round.
    /// Includes bodies that were destroyed outright, as of the next sample.
    /// </summary>
    public int Deaths { get; set; }

    /// <summary>
    /// Running total of crew brought back from death this round. Does not count turning into a zombie.
    /// </summary>
    public int Revivals { get; set; }

    /// <summary>
    /// Living crew who are carrying a gun and are not antagonists.
    /// </summary>
    public int Armed { get; set; }
    public int ArmedSecurity { get; set; }

    /// <summary>
    /// Running total of damage taken this round, by mind. Healing doesn't lower it, so compare two samples to see who
    /// was hurt between them. Leaves out crew who were never hurt, have left or can't be revived.
    /// </summary>
    public SortedDictionary<int, float> DamageTaken { get; } = new();

    /// <summary>
    /// Crew by primary department.
    /// </summary>
    public SortedDictionary<string, DepartmentSample> Departments { get; } = new();
}

public sealed record DepartmentSample
{
    public int Total { get; set; }
    public int Alive { get; set; }
}

/// <summary>
/// Player-controlled station AIs and borgs. Does not include xenoborgs.
/// </summary>
public sealed record SiliconSample
{
    public int Ais { get; set; }
    public int AisSubverted { get; set; }

    /// <summary>
    /// Laws scrambled by an ion storm, and not subverted by anyone.
    /// </summary>
    public int AisIonStormed { get; set; }
    public int Borgs { get; set; }
    public int BorgsSubverted { get; set; }

    /// <inheritdoc cref="AisIonStormed"/>
    public int BorgsIonStormed { get; set; }
}

public sealed record StationSample
{
    public string? AlertLevel { get; set; }

    /// <summary>
    /// Air alarms still standing. Badly damaged areas lose their alarms, so compare this with the first sample.
    /// </summary>
    public int AirAlarms { get; set; }

    /// <summary>
    /// Unpowered air alarms keep their last state, and are also included in the figures below.
    /// </summary>
    public int AirAlarmsUnpowered { get; set; }
    public int AirAlarmsWarning { get; set; }
    public int AirAlarmsDanger { get; set; }

    /// <summary>
    /// Machines that are switched on and need power from an APC. Like air alarms, these can be destroyed.
    /// </summary>
    public int PowerUsers { get; set; }
    public int PowerUsersPowered { get; set; }

    public int TradeStations { get; set; }
    public int TradeStationsHacked { get; set; }

    /// <summary>
    /// Balance of each cargo account.
    /// </summary>
    public SortedDictionary<string, int> Funds { get; } = new();

    /// <summary>
    /// Technologies unlocked on the station's best research server, out of those it could unlock.
    /// </summary>
    public int TechnologiesUnlocked { get; set; }
    public int TechnologiesAvailable { get; set; }

    /// <summary>
    /// Items that traitors can be told to steal.
    /// </summary>
    public int ObjectiveItems { get; set; }

    /// <summary>
    /// Steal groups of objective items that an antagonist is carrying.
    /// </summary>
    public List<string> ObjectiveItemsHeldByAntags { get; } = new();

    /// <summary>
    /// Steal groups of objective items that are off the station, and not carried by an antagonist.
    /// </summary>
    public List<string> ObjectiveItemsOffStation { get; } = new();
}

/// <summary>
/// Dangers that are not antagonists with a mind.
/// </summary>
public sealed record ThreatSample
{
    /// <summary>
    /// Living creatures on the station that are hostile to the crew and have no player, by prototype.
    /// </summary>
    public SortedDictionary<string, int> Hostiles { get; } = new();

    /// <summary>
    /// Living humanoid zombies on the station.
    /// </summary>
    public int Zombies { get; set; }

    /// <summary>
    /// Living humanoids who are infected but have not turned yet.
    /// </summary>
    public int PendingZombies { get; set; }

    public List<SingularitySample> Singularities { get; } = new();
}

public sealed record SingularitySample
{
    /// <summary>
    /// "singularity" or "tesla".
    /// </summary>
    public required string Kind { get; init; }

    /// <summary>
    /// Singularity level, or tesla energy.
    /// </summary>
    public required float Power { get; init; }

    /// <summary>
    /// Whether it is on the station or right next to it.
    /// </summary>
    public required bool OnStation { get; init; }

    /// <summary>
    /// How many of the four sides have a containment field. Anything under 4 can escape.
    /// </summary>
    public required int ContainedSides { get; init; }
}

public sealed record AntagSample
{
    /// <summary>
    /// Network ID of the mind. Follows one antagonist through a round, and matches the ID in the round's replay.
    /// </summary>
    public required int Mind { get; init; }

    /// <summary>
    /// Prototypes of the antagonist mind roles.
    /// </summary>
    public required List<string> Roles { get; init; }
    public required string? Job { get; init; }

    /// <summary>
    /// "alive", "critical", "dead" or "gone". Gone means that they can't be revived.
    /// </summary>
    public required string State { get; init; }
    public required bool OnStation { get; init; }
    public required bool Cuffed { get; init; }
    public required bool Zombie { get; init; }

    /// <summary>
    /// Running total of damage taken this round. Healing doesn't lower it.
    /// </summary>
    public required float DamageTaken { get; init; }

    /// <summary>
    /// Running total of damage done to each other player this round, by the victim's mind.
    /// Includes explosions from anything bought with their uplink, no matter who set them off.
    /// </summary>
    public required SortedDictionary<int, float> DamageDealt { get; init; }

    /// <summary>
    /// Like <see cref="DamageDealt"/>, but for other explosions, fire and poison. The game doesn't say who caused those,
    /// so this is a guess that blames the nearest living antagonist at the time.
    /// </summary>
    public required SortedDictionary<int, float> DamageAssumed { get; init; }

    /// <summary>
    /// Telecrystals left to spend, in their uplink or carried loose.
    /// </summary>
    public required float Telecrystals { get; init; }
    public required float TelecrystalsSpent { get; init; }

    /// <summary>
    /// Items they carry that are labelled as syndicate contraband, not counting telecrystals.
    /// Stealth items have no label.
    /// </summary>
    public required int SyndicateItems { get; init; }

    /// <summary>
    /// Items bought from their uplink that they still carry, labelled or not.
    /// </summary>
    public required int BoughtItemsCarried { get; init; }

    /// <summary>
    /// Items bought from their uplink that still exist somewhere else.
    /// </summary>
    public required int BoughtItemsElsewhere { get; init; }

    public required List<ObjectiveSample> Objectives { get; init; }
}

public sealed record ObjectiveSample
{
    public required string? Id { get; init; }

    /// <summary>
    /// From 0 to 1. Escape objectives stay at 0 until the shuttle leaves.
    /// </summary>
    public required float Progress { get; init; }
}
