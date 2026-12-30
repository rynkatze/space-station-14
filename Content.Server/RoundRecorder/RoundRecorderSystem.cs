using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using Content.Server.GameTicking;
using Content.Server.Maps;
using Content.Server.RoundEnd;
using Content.Server.Store.Systems;
using Content.Shared.CCVar;
using Content.Shared.Damage.Systems;
using Content.Shared.Explosion;
using Content.Shared.FixedPoint;
using Content.Shared.GameTicking;
using Content.Shared.GameTicking.Components;
using Content.Shared.Mind.Components;
using Content.Shared.Mobs;
using Content.Shared.Prototypes;
using Robust.Shared.Configuration;
using Robust.Shared.ContentPack;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Replays;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Server.RoundRecorder;

/// <summary>
/// Records how each round is going, so that rounds can be compared with how players said they felt.
/// It only observes the round. See <see cref="CCVars.RoundRecorderEnabled"/> to turn it on.
/// </summary>
/// <remarks>
/// Each round gets one file, with one JSON object per line. See <see cref="SampleRecord"/> for the measurements.
/// Lines are written as they happen, so a server crash only loses the time since the last one.
/// If the round is also being recorded as a replay, the file is copied into the replay.
/// </remarks>
public sealed partial class RoundRecorderSystem : EntitySystem
{
    /// <summary>
    /// Version of the file layout. Increase this when a field is removed or changes meaning.
    /// </summary>
    public const int SchemaVersion = 3;

    /// <summary>
    /// Name of the record inside a replay's data folder.
    /// </summary>
    public const string ReplayFileName = "round_record.jsonl";

    private const float MinimumInterval = 5f;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [Dependency] private IConfigurationManager _config = default!;
    [Dependency] private IGameMapManager _gameMap = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IReplayRecordingManager _replay = default!;
    [Dependency] private IResourceManager _resource = default!;
    [Dependency] private ISharedPlayerManager _player = default!;
    [Dependency] private ServerGameTicker _ticker = default!;

    /// <summary>
    /// The record of the current round, or of the last one until the next round starts.
    /// </summary>
    [ViewVariables]
    public ResPath? RecordPath { get; private set; }

    /// <summary>
    /// Whether this round is being recorded right now.
    /// </summary>
    [ViewVariables]
    public bool Recording { get; private set; }

    private TimeSpan _startTime;
    private TimeSpan _nextSample;
    private TimeSpan _interval;

    public override void Initialize()
    {
        base.Initialize();

        _replay.RecordingStopped2 += OnReplayStopped;
    }

    public override void Shutdown()
    {
        base.Shutdown();

        _replay.RecordingStopped2 -= OnReplayStopped;
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        if (!Recording || _timing.CurTime < _nextSample)
            return;

        _nextSample = _timing.CurTime + _interval;
        WriteSample();
    }

    [SubscribeLocalEvent]
    private void OnRunLevelChanged(GameRunLevelChangedEvent args)
    {
        if (args.New == GameRunLevel.InRound)
            StartRecording();
        else if (args.Old == GameRunLevel.InRound)
            StopRecording();
    }

    [SubscribeLocalEvent]
    private void OnRoundRestart(RoundRestartCleanupEvent args)
    {
        Recording = false;
        RecordPath = null;
    }

    [SubscribeLocalEvent]
    private void OnPrototypesReloaded(PrototypesReloadedEventArgs args)
    {
        if (args.WasModified<EntityPrototype>())
            _objectiveStealGroups = null;
    }

    [SubscribeLocalEvent]
    private void OnRuleAdded(ref GameRuleAddedEvent args)
    {
        WriteRule("added", args.Rule);
    }

    [SubscribeLocalEvent]
    private void OnRuleStarted(ref GameRuleStartedEvent args)
    {
        WriteRule("started", args.Rule);
    }

    [SubscribeLocalEvent]
    private void OnRuleEnded(ref GameRuleEndedEvent args)
    {
        WriteRule("ended", args.Rule);
    }

    [SubscribeLocalEvent]
    private void OnEvacCalled(ref EvacShuttleCalledEvent args)
    {
        Write(new EvacRecord
        {
            Time = GetTime(),
            Stage = "called",
            Source = GetEvacSource(args.Requester, args.Machine),
            Announcement = args.Announcement,
            ArrivesInSeconds = Math.Round(args.CountdownTime.TotalSeconds, 1),
        });
    }

    [SubscribeLocalEvent]
    private void OnEvacRecalled(ref EvacShuttleRecalledEvent args)
    {
        Write(new EvacRecord
        {
            Time = GetTime(),
            Stage = "recalled",
            Source = GetEvacSource(args.Requester, args.Machine),
        });
    }

    /// <summary>
    /// Counts crew deaths and revivals as they happen, since a sample would miss anything quick.
    /// </summary>
    [SubscribeLocalEvent]
    private void OnMobStateChanged(MobStateChangedEvent args)
    {
        if (!Recording || args.OldMobState != MobState.Dead && args.NewMobState != MobState.Dead)
            return;

        // The mind may have moved on to a ghost, so look at who was last in this body.
        if (!TryComp<MindContainerComponent>(args.Target, out var container)
            || container.LastMind is not { } mindId
            || !IsStationCrew(mindId))
        {
            return;
        }

        if (args.NewMobState == MobState.Dead)
        {
            if (_countedDead.Add(mindId))
                _deaths++;
        }
        else if (!_zombieQuery.HasComp(args.Target) && _countedDead.Remove(mindId))
        {
            _revivals++;
        }
    }

    /// <summary>
    /// Remembers who bought each item, so that a bomb can be traced back to them.
    /// </summary>
    [SubscribeLocalEvent]
    private void OnStoreBuyFinished(ref StoreBuyFinishedEvent args)
    {
        if (!Recording || !_storeQuery.TryComp(args.StoreUid, out var store))
            return;

        // Uplinks that don't belong to anyone, like a nuclear operative's, count as belonging to whoever holds them.
        if ((store.AccountOwner ?? GetMindBehind(args.StoreUid)) is not { } buyer)
            return;

        foreach (var bought in store.BoughtEntities)
        {
            // Only look inside new purchases, because an old bag may be holding someone else's bomb by now.
            if (TerminatingOrDeleted(bought) || !_purchasedBy.TryAdd(bought, buyer))
                continue;

            foreach (var item in GetCarried(bought))
            {
                _purchasedBy.TryAdd(item, buyer);
            }
        }
    }

    /// <summary>
    /// Explosion damage doesn't say where it came from, so take note of it just before it's dealt.
    /// </summary>
    [SubscribeLocalEvent]
    private void OnBeforeExplode(Entity<MindContainerComponent> ent, ref BeforeExplodeEvent args)
    {
        if (Recording)
            _explosionHits[ent] = (args.Cause, _timing.CurTick);
    }

    /// <summary>
    /// Adds up damage as it happens, since a sample would miss anything that was healed in between.
    /// This runs before the damage is applied, so that a killing blow still finds them alive.
    /// </summary>
    [SubscribeLocalEvent(before: [typeof(InjurableSystem)])]
    private void OnDamageDealt(Entity<MindContainerComponent> ent, ref DamageDealtEvent args)
    {
        if (!Recording || !args.AnyPositive || GetLastMind(ent) is not { } victim || _mobState.IsDead(ent))
            return;

        var total = FixedPoint2.Zero;
        var fireOrPoison = FixedPoint2.Zero;
        foreach (var (type, amount) in args.Damage.DamageDict)
        {
            // The event includes damage that they are immune to.
            if (!_damageable.CanBeDamagedBy(ent.Owner, type))
                continue;

            total += amount;
            if (amount > 0 && FireAndPoison.Contains(type))
                fireOrPoison += amount;
        }

        if (total <= 0)
            return;

        _damageTaken[victim] = _damageTaken.GetValueOrDefault(victim) + total;

        if (args.Origin is { } origin)
        {
            AddDamageBy(_damageDealt, GetMindBehind(origin), victim, total);
        }
        else if (_explosionHits.Remove(ent, out var hit) && hit.Tick == _timing.CurTick)
        {
            if (hit.Cause is { } cause && _purchasedBy.TryGetValue(cause, out var buyer))
                AddDamageBy(_damageDealt, buyer, victim, total);
            else
                AddDamageBy(_damageAssumed, GetNearestAntag(ent), victim, total);
        }
        // Low pressure burns a little too, so only count damage that is mostly fire or poison.
        else if (fireOrPoison > 0 && fireOrPoison * 2 >= total)
        {
            AddDamageBy(_damageAssumed, GetNearestAntag(ent), victim, FixedPoint2.Min(fireOrPoison, total));
        }
    }

    private void AddDamageBy(
        Dictionary<EntityUid, Dictionary<int, float>> damage,
        EntityUid? attacker,
        EntityUid victim,
        FixedPoint2 amount)
    {
        if (attacker == null || attacker == victim)
            return;

        var victims = damage.GetOrNew(attacker.Value);
        var victimId = GetNetEntity(victim).Id;
        victims[victimId] = victims.GetValueOrDefault(victimId) + amount.Float();
    }

    private void OnReplayStopped(ReplayRecordingStopped args)
    {
        if (RecordPath is not { } path)
            return;

        try
        {
            args.Writer.WriteBytes(args.Writer.BaseReplayPath / ReplayFileName, _resource.UserData.ReadAllBytes(path));
        }
        catch (Exception e)
        {
            Log.Error($"Failed to copy the round record into the replay: {e}");
        }
    }

    private void StartRecording()
    {
        Recording = false;
        RecordPath = null;
        _deaths = 0;
        _revivals = 0;
        _countedDead.Clear();
        _damageTaken.Clear();
        _damageDealt.Clear();
        _damageAssumed.Clear();
        _purchasedBy.Clear();
        _explosionHits.Clear();
        _ionStormed.Clear();

        if (!_config.GetCVar(CCVars.RoundRecorderEnabled))
            return;

        _startTime = _timing.CurTime;
        _nextSample = _startTime;
        _interval = TimeSpan.FromSeconds(Math.Max(MinimumInterval, _config.GetCVar(CCVars.RoundRecorderInterval)));

        var now = DateTime.UtcNow;
        try
        {
            var directory = new ResPath(_config.GetCVar(CCVars.RoundRecorderDirectory)).ToRootedPath();
            _resource.UserData.CreateDir(directory);
            RecordPath = directory / $"{now:yyyy_MM_dd-HH_mm_ss}-round_{_ticker.RoundId}.jsonl";
        }
        catch (Exception e)
        {
            Log.Error($"Failed to start a round record: {e}");
            return;
        }

        Recording = true;
        Write(new RoundStartRecord
        {
            Schema = SchemaVersion,
            RoundId = _ticker.RoundId,
            StartedAt = now,
            Map = _gameMap.GetSelectedMap()?.ID,
            Preset = _ticker.CurrentPreset?.ID,
            IntervalSeconds = (float) _interval.TotalSeconds,
            Players = _player.PlayerCount,
        });

        // The round's preset adds its rules before the round starts, so those events have already been and gone.
        var rules = EntityQueryEnumerator<GameRuleComponent>();
        while (rules.MoveNext(out var uid, out _))
        {
            WriteRule("added", uid);
            if (_ticker.IsGameRuleActive(uid))
                WriteRule("started", uid);
        }
    }

    private void StopRecording()
    {
        if (!Recording)
            return;

        WriteSample();
        Write(new RoundEndRecord
        {
            Time = GetTime(),
            Players = _player.PlayerCount,
        });
        Recording = false;
    }

    private void WriteSample()
    {
        SampleRecord sample;
        try
        {
            sample = TakeSample();
        }
        catch (Exception e)
        {
            // One bad sample shouldn't cost the rest of the round's data.
            Log.Error($"Failed to sample the round: {e}");
            return;
        }

        Write(sample);
    }

    private void WriteRule(string stage, EntityUid rule)
    {
        Write(new RuleRecord
        {
            Time = GetTime(),
            Stage = stage,
            Rule = Prototype(rule)?.ID,
        });
    }

    private void Write<T>(T record)
    {
        if (!Recording || RecordPath is not { } path)
            return;

        try
        {
            _resource.UserData.AppendAllText(path, JsonSerializer.Serialize(record, JsonOptions) + "\n");
        }
        catch (Exception e)
        {
            // Most likely a full disk. Stop here, or we would log this again every few seconds.
            Log.Error($"Failed to write to the round record, so the rest of this round won't be recorded: {e}");
            Recording = false;
        }
    }

    /// <summary>
    /// Seconds since the round started.
    /// </summary>
    private double GetTime()
    {
        return Math.Round((_timing.CurTime - _startTime).TotalSeconds, 1);
    }

    private static string GetEvacSource(EntityUid? requester, EntityUid? machine)
    {
        if (machine != null)
            return "console";

        return requester != null ? "command" : "other";
    }
}
