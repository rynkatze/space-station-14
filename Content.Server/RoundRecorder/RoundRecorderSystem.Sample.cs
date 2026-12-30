using System.Linq;
using System.Numerics;
using Content.Server.Atmos.Monitor.Components;
using Content.Server.Ghost.Roles;
using Content.Server.Objectives.Components;
using Content.Server.Power.Components;
using Content.Server.Tesla.Components;
using Content.Shared.AlertLevel;
using Content.Shared.Atmos.Monitor;
using Content.Shared.Atmos.Rotting;
using Content.Shared.Cargo.Components;
using Content.Shared.Contraband;
using Content.Shared.Cuffs;
using Content.Shared.Damage.Components;
using Content.Shared.Damage.Prototypes;
using Content.Shared.Damage.Systems;
using Content.Shared.Emag.Systems;
using Content.Shared.FixedPoint;
using Content.Shared.Ghost.Components;
using Content.Shared.Humanoid;
using Content.Shared.Mind;
using Content.Shared.Mind.Components;
using Content.Shared.Mobs.Components;
using Content.Shared.Mobs.Systems;
using Content.Shared.NPC.Components;
using Content.Shared.NPC.Prototypes;
using Content.Shared.NPC.Systems;
using Content.Shared.Objectives;
using Content.Shared.Objectives.Prototypes;
using Content.Shared.Objectives.Components;
using Content.Shared.Objectives.Systems;
using Content.Shared.Physics;
using Content.Shared.Research.Components;
using Content.Shared.Research.Prototypes;
using Content.Shared.Roles;
using Content.Shared.Roles.Components;
using Content.Shared.Roles.Jobs;
using Content.Shared.Silicons.Borgs.Components;
using Content.Shared.Silicons.Laws.Components;
using Content.Shared.Silicons.StationAi;
using Content.Shared.Singularity.Components;
using Content.Shared.Stacks;
using Content.Shared.Station.Components;
using Content.Shared.StationCrew.Components;
using Content.Shared.Store;
using Content.Shared.Store.Components;
using Content.Shared.Traits.Assorted;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Xenoborgs.Components;
using Content.Shared.Zombies;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Server.RoundRecorder;

public sealed partial class RoundRecorderSystem
{
    private static readonly ProtoId<CurrencyPrototype> Telecrystal = "Telecrystal";
    private static readonly ProtoId<ContrabandSeverityPrototype> SyndicateContraband = "Syndicate";
    private static readonly ProtoId<DepartmentPrototype> SecurityDepartment = "Security";
    private static readonly ProtoId<DepartmentPrototype> SiliconDepartment = "Silicon";
    private static readonly ProtoId<NpcFactionPrototype> CrewFaction = "NanoTrasen";
    private static readonly ProtoId<ObjectiveIssuerPrototype> SyndicateIssuer = "TheSyndicate";

    /// <summary>
    /// Damage from fire, poison and other harmful chemicals.
    /// </summary>
    private static readonly HashSet<ProtoId<DamageTypePrototype>> FireAndPoison = ["Heat", "Poison", "Caustic"];

    /// <summary>
    /// How far to look for a containment field on each side of a singularity or tesla.
    /// </summary>
    private const float ContainmentRange = 16f;

    /// <summary>
    /// How close a singularity or tesla has to be to a station to count as being on it.
    /// They eat the floor under themselves, so they are rarely on the station's grid.
    /// </summary>
    private const float SingularityStationRange = 10f;

    [Dependency] private DamageableSystem _damageable = default!;
    [Dependency] private EmagSystem _emag = default!;
    [Dependency] private GhostRoleSystem _ghostRole = default!;
    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private MobThresholdSystem _mobThreshold = default!;
    [Dependency] private NpcFactionSystem _faction = default!;
    [Dependency] private SharedCuffableSystem _cuffable = default!;
    [Dependency] private SharedJobSystem _job = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedMindSystem _mind = default!;
    [Dependency] private SharedObjectivesSystem _objectives = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private SharedRottingSystem _rotting = default!;
    [Dependency] private SharedTransformSystem _transform = default!;

    [Dependency] private EntityQuery<ApcPowerReceiverComponent> _powerQuery;
    [Dependency] private EntityQuery<ContainmentFieldComponent> _containmentFieldQuery;
    [Dependency] private EntityQuery<ContrabandComponent> _contrabandQuery;
    [Dependency] private EntityQuery<CurrencyComponent> _currencyQuery;
    [Dependency] private EntityQuery<DamageableComponent> _damageableQuery;
    [Dependency] private EntityQuery<GunComponent> _gunQuery;
    [Dependency] private EntityQuery<MindContainerComponent> _mindContainerQuery;
    [Dependency] private EntityQuery<MindRoleComponent> _mindRoleQuery;
    [Dependency] private EntityQuery<SiliconLawProviderComponent> _lawProviderQuery;
    [Dependency] private EntityQuery<StackComponent> _stackQuery;
    [Dependency] private EntityQuery<StationCrewMindRoleComponent> _crewRoleQuery;
    [Dependency] private EntityQuery<StationMemberComponent> _stationMemberQuery;
    [Dependency] private EntityQuery<StoreComponent> _storeQuery;
    [Dependency] private EntityQuery<TransformComponent> _xformQuery;
    [Dependency] private EntityQuery<UnrevivableComponent> _unrevivableQuery;
    [Dependency] private EntityQuery<XenoborgComponent> _xenoborgQuery;
    [Dependency] private EntityQuery<ZombieComponent> _zombieQuery;

    private int _deaths;
    private int _revivals;

    /// <summary>
    /// Crew minds that <see cref="_deaths"/> already includes, and that haven't been revived since.
    /// </summary>
    private readonly HashSet<EntityUid> _countedDead = new();

    /// <summary>
    /// Damage that each mind has taken this round, whether or not it was healed.
    /// </summary>
    private readonly Dictionary<EntityUid, FixedPoint2> _damageTaken = new();

    /// <summary>
    /// Damage that each mind has done to each other player this round.
    /// Victims are stored the way they are written, since their mind may be deleted later.
    /// </summary>
    private readonly Dictionary<EntityUid, Dictionary<int, float>> _damageDealt = new();

    /// <summary>
    /// Like <see cref="_damageDealt"/>, but for damage that was blamed on the nearest antagonist.
    /// </summary>
    private readonly Dictionary<EntityUid, Dictionary<int, float>> _damageAssumed = new();

    /// <summary>
    /// The mind that bought each item from an uplink. Kept after the item is gone, because bombs are deleted
    /// before their explosion hurts anyone.
    /// </summary>
    private readonly Dictionary<EntityUid, EntityUid> _purchasedBy = new();

    /// <summary>
    /// What exploded near each body last, and when.
    /// </summary>
    private readonly Dictionary<EntityUid, (EntityUid? Cause, GameTick Tick)> _explosionHits = new();

    /// <summary>
    /// AIs and borgs whose laws were scrambled by an ion storm.
    /// </summary>
    private readonly HashSet<EntityUid> _ionStormed = new();

    /// <summary>
    /// Every item group that a traitor can be told to steal. Built when first needed.
    /// </summary>
    private HashSet<ProtoId<StealTargetGroupPrototype>>? _objectiveStealGroups;

    /// <summary>
    /// Measures the round as it is right now.
    /// </summary>
    public SampleRecord TakeSample()
    {
        // CentComm, the nukie outpost and so on are not what we mean by "the station".
        var stations = new HashSet<EntityUid>();
        var stationQuery = EntityQueryEnumerator<StationEventEligibleComponent, StationDataComponent>();
        while (stationQuery.MoveNext(out var uid, out _, out _))
        {
            stations.Add(uid);
        }

        var stores = GetStoresByOwner();
        var crew = new CrewSample();
        var antags = new List<AntagSample>();
        var carriedByAntags = new HashSet<EntityUid>();

        var minds = EntityQueryEnumerator<MindComponent>();
        while (minds.MoveNext(out var mindId, out var mindComp))
        {
            var mind = new Entity<MindComponent>(mindId, mindComp);
            var antagRoles = GetAntagRoles(mind);

            if (IsStationCrew(mindId))
                SampleCrewMember(mind, antagRoles.Count > 0, stations, crew);

            if (antagRoles.Count > 0)
                antags.Add(SampleAntag(mind, antagRoles, stations, stores, carriedByAntags));
        }

        crew.Deaths = _deaths;
        crew.Revivals = _revivals;

        return new SampleRecord
        {
            Time = GetTime(),
            Players = SamplePlayers(),
            Crew = crew,
            Silicons = SampleSilicons(),
            Station = SampleStation(stations, carriedByAntags),
            Threats = SampleThreats(stations),
            Antags = antags,
        };
    }

    private PlayerSample SamplePlayers()
    {
        var sample = new PlayerSample { OpenGhostRoles = _ghostRole.GetGhostRoleCount() };
        foreach (var session in _player.Sessions)
        {
            if (session.Status != SessionStatus.InGame || session.AttachedEntity is not { } attached)
                continue;

            sample.InGame++;
            if (HasComp<GhostComponent>(attached))
                sample.Ghosts++;
        }

        return sample;
    }

    #region Crew

    /// <summary>
    /// Whether this mind joined as a member of the station's crew. AIs and borgs are counted separately.
    /// </summary>
    private bool IsStationCrew(EntityUid mindId)
    {
        if (!TryComp<MindComponent>(mindId, out var mind)
            || !mind.MindRoleContainer.ContainedEntities.Any(_crewRoleQuery.HasComp))
        {
            return false;
        }

        return !_job.MindIsInDepartment(mindId, SiliconDepartment);
    }

    private void SampleCrewMember(
        Entity<MindComponent> mind,
        bool isAntag,
        HashSet<EntityUid> stations,
        CrewSample crew)
    {
        var body = mind.Comp.OwnedEntity;
        var state = GetLifeState(mind);
        if (state == LifeState.Left)
        {
            crew.Total++;
            crew.Left++;
            return;
        }

        // Bodies that are destroyed outright never change to the dead state, so we only find out here.
        if (state is LifeState.Dead or LifeState.Gone && _countedDead.Add(mind))
            _deaths++;

        var alive = state is LifeState.Alive or LifeState.Critical;
        var onStation = body != null && IsOnStation(body.Value, stations);

        crew.Total++;
        switch (state)
        {
            case LifeState.Alive:
                crew.Alive++;
                if (IsBadlyHurt(body!.Value))
                    crew.BadlyHurt++;
                break;
            case LifeState.Critical:
                crew.Alive++;
                crew.Critical++;
                break;
            case LifeState.Dead:
                crew.DeadRevivable++;
                break;
            case LifeState.Gone:
                crew.DeadUnrevivable++;
                break;
        }

        if (state != LifeState.Gone && _damageTaken.TryGetValue(mind, out var damage))
            crew.DamageTaken.Add(GetNetEntity(mind).Id, damage.Float());

        if (alive && !onStation)
            crew.AliveOffStation++;
        else if (!alive && !onStation)
            crew.DeadOffStation++;

        DepartmentPrototype? department = null;
        if (_job.MindTryGetJobId(mind, out var job) && job != null)
            _job.TryGetPrimaryDepartment(job.Value, out department);

        var departmentId = department?.ID ?? "None";
        if (!crew.Departments.TryGetValue(departmentId, out var departmentSample))
        {
            departmentSample = new DepartmentSample();
            crew.Departments.Add(departmentId, departmentSample);
        }

        departmentSample.Total++;

        if (!alive)
            return;

        departmentSample.Alive++;

        if (isAntag || !GetCarried(body!.Value).Any(_gunQuery.HasComp))
            return;

        crew.Armed++;
        if (departmentId == SecurityDepartment)
            crew.ArmedSecurity++;
    }

    private enum LifeState : byte
    {
        Alive,
        Critical,
        Dead,
        Gone,
        Left,
    }

    private LifeState GetLifeState(Entity<MindComponent> mind)
    {
        if (HasLeft(mind))
            return LifeState.Left;

        if (mind.Comp.OwnedEntity is not { } body || TerminatingOrDeleted(body))
            return LifeState.Gone;

        // Crew who were made into a borg or xenoborg keep playing, but no longer as crew.
        if (HasComp<BorgChassisComponent>(body))
            return LifeState.Gone;

        // Zombies move around, but the person is gone. This has to come before the alive check.
        // It also covers bodies that were gibbed or ghosted out of, since those minds have no mob left.
        if (_mind.IsCharacterDeadIc(mind.Comp))
        {
            return _mind.IsCharacterUnrevivableIc(mind.Comp)
                   || _unrevivableQuery.HasComp(body)
                   || _rotting.IsRotten(body)
                ? LifeState.Gone
                : LifeState.Dead;
        }

        return _mobState.IsCritical(body) ? LifeState.Critical : LifeState.Alive;
    }

    /// <summary>
    /// Whether the player walked away from a living body, by going into cryosleep or by ghosting.
    /// </summary>
    private bool HasLeft(Entity<MindComponent> mind)
    {
        if (mind.Comp.OwnedEntity is { } owned && !TerminatingOrDeleted(owned) && !HasComp<GhostComponent>(owned))
            return false;

        return TryGetEntity(mind.Comp.OriginalOwnedEntity, out var original)
               && !TerminatingOrDeleted(original)
               && !_zombieQuery.HasComp(original)
               && HasComp<MobStateComponent>(original)
               && !_mobState.IsDead(original.Value);
    }

    private bool IsBadlyHurt(EntityUid body)
    {
        return _damageableQuery.TryComp(body, out var damageable)
               && _mobThreshold.TryGetIncapPercentage(body, _damageable.GetTotalDamage((body, damageable)), out var percentage)
               && percentage >= 0.5;
    }

    #endregion

    #region Antagonists

    private List<string> GetAntagRoles(Entity<MindComponent> mind)
    {
        var roles = new List<string>();
        foreach (var role in mind.Comp.MindRoleContainer.ContainedEntities)
        {
            if (_mindRoleQuery.TryComp(role, out var roleComp) && roleComp.Antag)
                roles.Add(Prototype(role)?.ID ?? "Unknown");
        }

        return roles;
    }

    private AntagSample SampleAntag(
        Entity<MindComponent> mind,
        List<string> roles,
        HashSet<EntityUid> stations,
        Dictionary<EntityUid, List<StoreComponent>> storesByOwner,
        HashSet<EntityUid> carriedByAntags)
    {
        var body = mind.Comp.OwnedEntity;
        if (TerminatingOrDeleted(body))
            body = null;

        var stores = storesByOwner.GetValueOrDefault(mind.Owner)?.ToHashSet() ?? new HashSet<StoreComponent>();
        var carried = new HashSet<EntityUid>();
        var syndicateItems = 0;
        var telecrystals = 0f;

        if (body != null)
        {
            foreach (var item in GetCarried(body.Value))
            {
                carried.Add(item);

                // Telecrystals are labelled as syndicate contraband too, but we already count them on their own.
                if (_currencyQuery.TryComp(item, out var currency)
                    && currency.Price.TryGetValue(Telecrystal, out var value))
                {
                    telecrystals += value.Float() * (_stackQuery.CompOrNull(item)?.Count ?? 1);
                }
                else if (_contrabandQuery.TryComp(item, out var contraband)
                         && contraband.Severity == SyndicateContraband)
                {
                    syndicateItems++;
                }

                // An uplink that isn't tied to anyone until it is first used, like a nuclear operative's.
                if (_storeQuery.TryComp(item, out var store) && store.AccountOwner == null)
                    stores.Add(store);
            }
        }

        carriedByAntags.UnionWith(carried);

        var spent = 0f;
        var boughtCarried = 0;
        var boughtElsewhere = 0;
        foreach (var store in stores)
        {
            if (store.Balance.TryGetValue(Telecrystal, out var balance))
                telecrystals += balance.Float();

            if (store.BalanceSpent.TryGetValue(Telecrystal, out var storeSpent))
                spent += storeSpent.Float();

            foreach (var bought in store.BoughtEntities)
            {
                if (carried.Contains(bought))
                    boughtCarried++;
                else if (!TerminatingOrDeleted(bought))
                    boughtElsewhere++;
            }
        }

        var objectives = new List<ObjectiveSample>();
        foreach (var objective in mind.Comp.Objectives)
        {
            if (TerminatingOrDeleted(objective))
                continue;

            objectives.Add(new ObjectiveSample
            {
                Id = Prototype(objective)?.ID,
                Progress = _objectives.GetProgress(objective, mind) ?? 0f,
            });
        }

        _job.MindTryGetJobId(mind, out var job);

        return new AntagSample
        {
            Mind = GetNetEntity(mind).Id,
            Roles = roles,
            Job = job,
            State = GetAntagState(mind),
            OnStation = body != null && IsOnStation(body.Value, stations),
            Cuffed = body != null && _cuffable.IsCuffed(body.Value),
            Zombie = _zombieQuery.HasComp(body),
            DamageTaken = _damageTaken.GetValueOrDefault(mind).Float(),
            DamageDealt = new(_damageDealt.GetValueOrDefault(mind) ?? new()),
            DamageAssumed = new(_damageAssumed.GetValueOrDefault(mind) ?? new()),
            Telecrystals = telecrystals,
            TelecrystalsSpent = spent,
            SyndicateItems = syndicateItems,
            BoughtItemsCarried = boughtCarried,
            BoughtItemsElsewhere = boughtElsewhere,
            Objectives = objectives,
        };
    }

    /// <summary>
    /// Unlike crew, an antagonist who is a zombie, a borg or an AI is still a danger. So this looks at whether their
    /// current body is up and about, and not at whether they are still the same person.
    /// </summary>
    private string GetAntagState(Entity<MindComponent> mind)
    {
        if (mind.Comp.OwnedEntity is { } body && !TerminatingOrDeleted(body))
        {
            if (HasComp<StationAiHeldComponent>(body) || _mobState.IsAlive(body))
                return "alive";

            if (_mobState.IsCritical(body))
                return "critical";
        }

        return GetLifeState(mind) == LifeState.Dead ? "dead" : "gone";
    }

    /// <summary>
    /// The mind that is in this body, or that was last in it.
    /// </summary>
    private EntityUid? GetLastMind(EntityUid body)
    {
        return _mindContainerQuery.CompOrNull(body)?.LastMind is { } mind && !TerminatingOrDeleted(mind)
            ? mind
            : null;
    }

    /// <summary>
    /// The mind of this entity, or of whoever is holding it. Some guns count themselves as the source of their damage.
    /// </summary>
    private EntityUid? GetMindBehind(EntityUid uid)
    {
        while (_xformQuery.TryComp(uid, out var xform))
        {
            if (GetLastMind(uid) is { } mind)
                return mind;

            uid = xform.ParentUid;
        }

        return null;
    }

    /// <summary>
    /// The living antagonist who is closest to an entity. Gives the entity's own mind if they are one.
    /// </summary>
    private EntityUid? GetNearestAntag(EntityUid uid)
    {
        var position = _transform.GetMapCoordinates(uid);
        EntityUid? nearest = null;
        var nearestDistance = float.PositiveInfinity;

        var minds = EntityQueryEnumerator<MindComponent>();
        while (minds.MoveNext(out var mindId, out var mind))
        {
            if (mind.OwnedEntity is not { } body
                || !mind.MindRoleContainer.ContainedEntities.Any(role => _mindRoleQuery.CompOrNull(role)?.Antag == true)
                || GetAntagState((mindId, mind)) is not ("alive" or "critical"))
            {
                continue;
            }

            var other = _transform.GetMapCoordinates(body);
            var distance = (other.Position - position.Position).LengthSquared();
            if (other.MapId != position.MapId || distance >= nearestDistance)
                continue;

            nearest = mindId;
            nearestDistance = distance;
        }

        return nearest;
    }

    private Dictionary<EntityUid, List<StoreComponent>> GetStoresByOwner()
    {
        var stores = new Dictionary<EntityUid, List<StoreComponent>>();
        var query = EntityQueryEnumerator<StoreComponent>();
        while (query.MoveNext(out _, out var store))
        {
            if (store.AccountOwner is { } owner)
                stores.GetOrNew(owner).Add(store);
        }

        return stores;
    }

    #endregion

    private SiliconSample SampleSilicons()
    {
        var sample = new SiliconSample();

        var ais = EntityQueryEnumerator<StationAiHeldComponent, MindContainerComponent>();
        while (ais.MoveNext(out var uid, out _, out var mind))
        {
            if (!mind.HasMind)
                continue;

            sample.Ais++;
            if (IsSubverted(uid))
                sample.AisSubverted++;
            else if (_ionStormed.Contains(uid))
                sample.AisIonStormed++;
        }

        var borgs = EntityQueryEnumerator<BorgChassisComponent, MindContainerComponent>();
        while (borgs.MoveNext(out var uid, out _, out var mind))
        {
            if (!mind.HasMind || _xenoborgQuery.HasComp(uid) || !_mobState.IsAlive(uid))
                continue;

            sample.Borgs++;
            if (IsSubverted(uid))
                sample.BorgsSubverted++;
            else if (_ionStormed.Contains(uid))
                sample.BorgsIonStormed++;
        }

        return sample;
    }

    /// <summary>
    /// Whether this AI or borg was made to work against the station.
    /// The game marks ion storms as subversion too, but their laws are random and mostly harmless.
    /// </summary>
    private bool IsSubverted(EntityUid silicon)
    {
        return _lawProviderQuery.TryComp(silicon, out var laws)
               && laws.Subverted
               && (!_ionStormed.Contains(silicon) || _emag.CheckFlag(silicon, EmagType.Interaction));
    }

    [SubscribeLocalEvent]
    private void OnIonStorm(Entity<IonStormTargetComponent> ent, ref IonStormLawsEvent args)
    {
        _ionStormed.Add(ent);
    }

    #region Station

    private StationSample SampleStation(HashSet<EntityUid> stations, HashSet<EntityUid> carriedByAntags)
    {
        var sample = new StationSample();

        foreach (var station in stations)
        {
            // There is only one of these in practice.
            sample.AlertLevel ??= CompOrNull<AlertLevelComponent>(station)?.CurrentAlertLevel;

            if (!TryComp<StationBankAccountComponent>(station, out var bank))
                continue;

            foreach (var (account, balance) in bank.Accounts)
            {
                sample.Funds[account] = sample.Funds.GetValueOrDefault(account) + balance;
            }
        }

        var alarms = EntityQueryEnumerator<AirAlarmComponent, TransformComponent>();
        while (alarms.MoveNext(out var uid, out var alarm, out var xform))
        {
            if (!IsOnStation(xform, stations))
                continue;

            sample.AirAlarms++;
            if (_powerQuery.TryComp(uid, out var power) && !power.Powered)
                sample.AirAlarmsUnpowered++;

            if (alarm.State == AtmosAlarmType.Warning)
                sample.AirAlarmsWarning++;
            else if (alarm.State == AtmosAlarmType.Danger)
                sample.AirAlarmsDanger++;
        }

        var receivers = EntityQueryEnumerator<ApcPowerReceiverComponent, TransformComponent>();
        while (receivers.MoveNext(out _, out var receiver, out var xform))
        {
            if (!receiver.NeedsPower || receiver.PowerDisabled || !IsOnStation(xform, stations))
                continue;

            sample.PowerUsers++;
            if (receiver.Powered)
                sample.PowerUsersPowered++;
        }

        var tradeStations = EntityQueryEnumerator<TradeStationComponent>();
        while (tradeStations.MoveNext(out _, out var tradeStation))
        {
            sample.TradeStations++;
            if (tradeStation.Hacked)
                sample.TradeStationsHacked++;
        }

        SampleResearch(stations, sample);
        SampleObjectiveItems(stations, carriedByAntags, sample);
        return sample;
    }

    private void SampleResearch(HashSet<EntityUid> stations, StationSample sample)
    {
        var servers = EntityQueryEnumerator<ResearchServerComponent, TechnologyDatabaseComponent, TransformComponent>();
        while (servers.MoveNext(out _, out _, out var database, out var xform))
        {
            if (!IsOnStation(xform, stations))
                continue;

            if (sample.TechnologiesAvailable != 0
                && database.UnlockedTechnologies.Count <= sample.TechnologiesUnlocked)
            {
                continue;
            }

            sample.TechnologiesUnlocked = database.UnlockedTechnologies.Count;
            sample.TechnologiesAvailable = 0;
            foreach (var discipline in database.SupportedDisciplines)
            {
                sample.TechnologiesAvailable += ProtoMan.EnumeratePrototypes<TechnologyPrototype>()
                    .Count(tech => !tech.Hidden && tech.Discipline == discipline);
            }
        }
    }

    private void SampleObjectiveItems(
        HashSet<EntityUid> stations,
        HashSet<EntityUid> carriedByAntags,
        StationSample sample)
    {
        _objectiveStealGroups ??= GetObjectiveStealGroups();

        var items = EntityQueryEnumerator<StealTargetComponent, TransformComponent>();
        while (items.MoveNext(out var uid, out var target, out var xform))
        {
            // Skip anything not in the world, such as items on a map that isn't in play yet.
            if (xform.MapID == MapId.Nullspace)
                continue;

            foreach (var group in target.StealGroup)
            {
                if (!_objectiveStealGroups.Contains(group))
                    continue;

                sample.ObjectiveItems++;
                if (carriedByAntags.Contains(uid))
                    sample.ObjectiveItemsHeldByAntags.Add(group);
                else if (!IsOnStation(xform, stations))
                    sample.ObjectiveItemsOffStation.Add(group);
            }
        }
    }

    private HashSet<ProtoId<StealTargetGroupPrototype>> GetObjectiveStealGroups()
    {
        var groups = new HashSet<ProtoId<StealTargetGroupPrototype>>();
        foreach (var prototype in ProtoMan.EnumeratePrototypes<EntityPrototype>())
        {
            if (!prototype.Abstract
                && prototype.TryComp<StealConditionComponent>(out var steal, Factory)
                && prototype.TryComp<ObjectiveComponent>(out var objective, Factory)
                && objective.Issuer == SyndicateIssuer)
            {
                groups.Add(steal.StealGroup);
            }
        }

        return groups;
    }

    #endregion

    #region Other threats

    private ThreatSample SampleThreats(HashSet<EntityUid> stations)
    {
        var sample = new ThreatSample();

        var mobs = EntityQueryEnumerator<NpcFactionMemberComponent, MobStateComponent, TransformComponent>();
        while (mobs.MoveNext(out var uid, out var faction, out var mobState, out var xform))
        {
            // Anything with a player in it is either crew or an antagonist, and is counted there.
            if (!_mobState.IsAlive(uid, mobState)
                || !IsOnStation(xform, stations)
                || _mindContainerQuery.TryComp(uid, out var mind) && mind.HasMind
                || !_faction.IsFactionHostile(CrewFaction, (uid, faction)))
            {
                continue;
            }

            var id = Prototype(uid)?.ID ?? "Unknown";
            sample.Hostiles[id] = sample.Hostiles.GetValueOrDefault(id) + 1;
        }

        var zombies = EntityQueryEnumerator<ZombieComponent, HumanoidProfileComponent, TransformComponent>();
        while (zombies.MoveNext(out var uid, out _, out _, out var xform))
        {
            if (_mobState.IsAlive(uid) && IsOnStation(xform, stations))
                sample.Zombies++;
        }

        var pending = EntityQueryEnumerator<PendingZombieComponent, HumanoidProfileComponent>();
        while (pending.MoveNext(out var uid, out _, out _))
        {
            if (!_mobState.IsDead(uid))
                sample.PendingZombies++;
        }

        var singularities = EntityQueryEnumerator<SingularityComponent, TransformComponent>();
        while (singularities.MoveNext(out var uid, out var singularity, out var xform))
        {
            sample.Singularities.Add(SampleSingularity(uid, xform, "singularity", singularity.Level, stations));
        }

        var teslas = EntityQueryEnumerator<TeslaEnergyBallComponent, TransformComponent>();
        while (teslas.MoveNext(out var uid, out var tesla, out var xform))
        {
            sample.Singularities.Add(SampleSingularity(uid, xform, "tesla", tesla.Energy, stations));
        }

        return sample;
    }

    private SingularitySample SampleSingularity(
        EntityUid uid,
        TransformComponent xform,
        string kind,
        float power,
        HashSet<EntityUid> stations)
    {
        // Check against the grid's rotation, since that is what the fields line up with.
        var (position, rotation) = _transform.GetWorldPositionRotation(xform);
        if (xform.GridUid is { } grid)
            rotation = _transform.GetWorldRotation(grid);

        var sides = 0;
        foreach (var direction in new[] { Direction.North, Direction.East, Direction.South, Direction.West })
        {
            var ray = new CollisionRay(
                position,
                (direction.ToAngle() + rotation).ToVec(),
                (int) CollisionGroup.FullTileMask);

            if (_physics.IntersectRay(xform.MapID, ray, ContainmentRange, uid, returnOnFirstHit: false)
                .Any(hit => _containmentFieldQuery.HasComp(hit.HitEntity)))
            {
                sides++;
            }
        }

        var grids = new List<Entity<MapGridComponent>>();
        _map.FindGridsIntersecting(
            xform.MapID,
            Box2.CenteredAround(position, new Vector2(SingularityStationRange * 2)),
            ref grids);

        return new SingularitySample
        {
            Kind = kind,
            Power = power,
            OnStation = grids.Any(grid => _stationMemberQuery.TryComp(grid, out var member)
                                          && stations.Contains(member.Station)),
            ContainedSides = sides,
        };
    }

    #endregion

    private bool IsOnStation(EntityUid uid, HashSet<EntityUid> stations)
    {
        return IsOnStation(_xformQuery.Comp(uid), stations);
    }

    private bool IsOnStation(TransformComponent xform, HashSet<EntityUid> stations)
    {
        return _stationMemberQuery.TryComp(xform.GridUid, out var member) && stations.Contains(member.Station);
    }

    /// <summary>
    /// Everything on or inside an entity, however deeply it is packed away.
    /// </summary>
    private IEnumerable<EntityUid> GetCarried(EntityUid uid)
    {
        var parents = new Stack<EntityUid>();
        parents.Push(uid);
        while (parents.TryPop(out var parent))
        {
            var children = _xformQuery.Comp(parent).ChildEnumerator;
            while (children.MoveNext(out var child))
            {
                parents.Push(child);
                yield return child;
            }
        }
    }
}
