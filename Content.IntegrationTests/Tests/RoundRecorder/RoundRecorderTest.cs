#nullable enable
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Content.IntegrationTests.Fixtures;
using Content.IntegrationTests.Fixtures.Attributes;
using Content.IntegrationTests.Utility;
using Content.Server.Explosion.EntitySystems;
using Content.Server.GameTicking;
using Content.Server.Mind;
using Content.Server.RoundEnd;
using Content.Server.RoundRecorder;
using Content.Server.Zombies;
using Content.Shared.Administration.Systems;
using Content.Shared.CCVar;
using Content.Shared.Damage;
using Content.Shared.Damage.Prototypes;
using Content.Shared.Damage.Systems;
using Content.Shared.Emag.Components;
using Content.Shared.Emag.Systems;
using Content.Shared.FixedPoint;
using Content.Shared.GameTicking;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Systems;
using Content.Shared.Roles;
using Content.Shared.Roles.Components;
using Content.Shared.Silicons.Laws;
using Content.Shared.Silicons.Laws.Components;
using Content.Shared.Store;
using Content.Shared.Store.Components;
using Robust.Shared;
using Robust.Shared.ContentPack;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;
using Robust.Shared.Replays;
using Robust.Shared.Utility;

namespace Content.IntegrationTests.Tests.RoundRecorder;

[TestOf(typeof(RoundRecorderSystem))]
public sealed class RoundRecorderTest : GameTest
{
    private const string TraitorAntag = "Traitor";
    private const string TraitorRule = "Traitor";
    private const int DummyPlayers = 5;

    private static readonly ProtoId<DamageTypePrototype> Blunt = "Blunt";
    private static readonly ProtoId<DamageTypePrototype> Heat = "Heat";
    private static readonly ProtoId<DamageTypePrototype> Poison = "Poison";
    private static readonly ProtoId<DamageTypePrototype> Asphyxiation = "Asphyxiation";
    private static readonly ProtoId<DamageTypePrototype> Structural = "Structural";

    public override PoolSettings PoolSettings => new()
    {
        Dirty = true,
        DummyTicker = false,
        Connected = true,
        InLobby = true,
        Map = PoolManager.TestStation,
    };

    [SidedDependency(Side.Server)] private DamageableSystem _sDamageable = default!;
    [SidedDependency(Side.Server)] private IReplayRecordingManager _sReplay = default!;
    [SidedDependency(Side.Server)] private IResourceManager _sResource = default!;
    [SidedDependency(Side.Server)] private MindSystem _sMind = default!;
    [SidedDependency(Side.Server)] private MobStateSystem _sMobState = default!;
    [SidedDependency(Side.Server)] private RejuvenateSystem _sRejuvenate = default!;
    [SidedDependency(Side.Server)] private SharedRoleSystem _sRole = default!;
    [SidedDependency(Side.Server)] private RoundEndSystem _sRoundEnd = default!;
    [SidedDependency(Side.Server)] private RoundRecorderSystem _sRecorder = default!;
    [SidedDependency(Side.Server)] private ServerGameTicker _sTicker = default!;
    [SidedDependency(Side.Server)] private ZombieSystem _sZombie = default!;

    private EntityUid PlayerBody => Pair.Player!.AttachedEntity!.Value;

    [Test]
    [Description("Checks that nothing is recorded unless a server asks for it.")]
    public async Task DisabledByDefault()
    {
        await StartRound();

        Assert.That(_sRecorder.Recording, Is.False);
        Assert.That(_sRecorder.RecordPath, Is.Null);
    }

    [Test]
    [EnsureCVar(Side.Server, typeof(CCVars), nameof(CCVars.RoundRecorderEnabled), true)]
    [EnsureCVar(Side.Server, typeof(CCVars), nameof(CCVars.RoundRecorderInterval), 5f)]
    [Description("Plays a traitor round from start to end, and checks what ends up in the file.")]
    public async Task RecordsWholeRound()
    {
        await StartRound(traitor: true);
        Assert.That(_sRecorder.Recording, Is.True);
        await RunSeconds(6);

        await Server.WaitPost(() => _sRoundEnd.RequestRoundEnd(checkCooldown: false));
        await RunTicksSync(5);
        await Server.WaitPost(() => _sRoundEnd.CancelRoundEndCountdown(forceRecall: true));
        await RunTicksSync(5);
        await Server.WaitPost(() => _sTicker.EndRound());
        await RunTicksSync(5);
        Assert.That(_sRecorder.Recording, Is.False);

        var text = ReadRecord();
        var lines = Parse(text);

        Assert.That(lines[0].GetProperty("type").GetString(), Is.EqualTo("start"));
        Assert.That(lines[0].GetProperty("schema").GetInt32(), Is.EqualTo(RoundRecorderSystem.SchemaVersion));
        Assert.That(lines[0].GetProperty("map").GetString(), Is.EqualTo(PoolManager.TestStation));
        Assert.That(lines[^1].GetProperty("type").GetString(), Is.EqualTo("end"));

        // One at the start, at least one more after five seconds, and one at the end.
        var samples = OfType(lines, "sample");
        Assert.That(samples, Has.Count.GreaterThanOrEqualTo(3));

        // This rule was added in the lobby, before recording began.
        var ruleStages = OfType(lines, "rule")
            .Where(line => line.GetProperty("rule").GetString() == TraitorRule)
            .Select(line => line.GetProperty("stage").GetString());
        Assert.That(ruleStages, Is.EquivalentTo(new[] { "added", "started" }));

        var evacStages = OfType(lines, "evac").Select(line => line.GetProperty("stage").GetString());
        Assert.That(evacStages, Is.EqualTo(new[] { "called", "recalled" }));

        var last = samples[^1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(last.GetProperty("players").GetProperty("inGame").GetInt32(), Is.EqualTo(DummyPlayers + 1));
            Assert.That(last.GetProperty("crew").GetProperty("total").GetInt32(), Is.EqualTo(DummyPlayers + 1));
            Assert.That(last.GetProperty("crew").GetProperty("alive").GetInt32(), Is.EqualTo(DummyPlayers + 1));
            Assert.That(last.GetProperty("crew").GetProperty("aliveOffStation").GetInt32(), Is.Zero);
        }

        var antag = last.GetProperty("antags").EnumerateArray().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(antag.GetProperty("roles")[0].GetString(), Is.EqualTo("MindRoleTraitor"));
            Assert.That(antag.GetProperty("state").GetString(), Is.EqualTo("alive"));
            Assert.That(antag.GetProperty("telecrystals").GetSingle(), Is.EqualTo(20));
            Assert.That(antag.GetProperty("telecrystalsSpent").GetSingle(), Is.Zero);
            Assert.That(antag.GetProperty("objectives").GetArrayLength(), Is.GreaterThan(0));
        }

        // Records end up in replays, which may be public.
        await Server.WaitAssertion(() =>
        {
            foreach (var session in Server.PlayerMan.Sessions)
            {
                Assert.That(text, Does.Not.Contain(session.Name));
                Assert.That(text, Does.Not.Contain(session.UserId.ToString()));
                Assert.That(text, Does.Not.Contain(SEntMan.GetComponent<MetaDataComponent>(session.AttachedEntity!.Value).EntityName));
            }
        });
    }

    [Test]
    [EnsureCVar(Side.Server, typeof(CCVars), nameof(CCVars.RoundRecorderEnabled), true)]
    [Description("Checks that crew are counted properly as they are hurt, killed, revived and zombified.")]
    public async Task TracksCrewHealth()
    {
        await StartRound();

        await Server.WaitAssertion(() =>
        {
            var sample = _sRecorder.TakeSample();
            Assert.That(sample.Crew.Alive, Is.EqualTo(DummyPlayers + 1));
            Assert.That(sample.Antags, Is.Empty);

            _sMobState.ChangeMobState(PlayerBody, MobState.Critical);
            sample = _sRecorder.TakeSample();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sample.Crew.Alive, Is.EqualTo(DummyPlayers + 1));
                Assert.That(sample.Crew.Critical, Is.EqualTo(1));
                Assert.That(sample.Crew.Deaths, Is.Zero);
            }

            _sMobState.ChangeMobState(PlayerBody, MobState.Dead);
            sample = _sRecorder.TakeSample();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sample.Crew.Alive, Is.EqualTo(DummyPlayers));
                Assert.That(sample.Crew.DeadRevivable, Is.EqualTo(1));
                Assert.That(sample.Crew.DeadUnrevivable, Is.Zero);
                Assert.That(sample.Crew.Deaths, Is.EqualTo(1));
                Assert.That(sample.Crew.Revivals, Is.Zero);
            }

            _sRejuvenate.PerformRejuvenate(PlayerBody);
            sample = _sRecorder.TakeSample();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sample.Crew.Alive, Is.EqualTo(DummyPlayers + 1));
                Assert.That(sample.Crew.DeadRevivable, Is.Zero);
                Assert.That(sample.Crew.Revivals, Is.EqualTo(1));
            }

            _sZombie.ZombifyEntity(PlayerBody);
            sample = _sRecorder.TakeSample();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sample.Crew.Alive, Is.EqualTo(DummyPlayers));
                Assert.That(sample.Crew.DeadUnrevivable, Is.EqualTo(1));
                Assert.That(sample.Crew.Revivals, Is.EqualTo(1));
                Assert.That(sample.Threats.Zombies, Is.EqualTo(1));
            }

            // Zombies lose this role when the round restarts, and the game logs an error if their mind has no body by then.
            Assert.That(_sMind.TryGetMind(PlayerBody, out var mindId, out _));
            _sRole.MindRemoveRole<ZombieRoleComponent>(mindId);
        });
    }

    [Test]
    [EnsureCVar(Side.Server, typeof(CCVars), nameof(CCVars.RoundRecorderEnabled), true)]
    [Description("Checks that damage is added up for whoever took it and whoever caused it.")]
    public async Task TracksDamage()
    {
        await StartRound(traitor: true);

        await Server.WaitAssertion(() =>
        {
            Assert.That(_sMind.TryGetMind(PlayerBody, out var traitorMind, out _));
            var others = Server.PlayerMan.Sessions.Where(session => session != Pair.Player).ToList();
            var victim = others[0].AttachedEntity!.Value;
            var secondVictim = others[1].AttachedEntity!.Value;
            Assert.That(_sMind.TryGetMind(victim, out var victimMind, out _));
            Assert.That(_sMind.TryGetMind(secondVictim, out var secondMind, out _));
            var traitorId = SEntMan.GetNetEntity(traitorMind).Id;
            var victimId = SEntMan.GetNetEntity(victimMind).Id;
            var secondId = SEntMan.GetNetEntity(secondMind).Id;

            // Whatever happened as the round started doesn't matter here.
            var before = _sRecorder.TakeSample();
            var takenBefore = before.Crew.DamageTaken.GetValueOrDefault(victimId);

            Hurt(victim, Blunt, 20, origin: PlayerBody);
            Hurt(victim, Blunt, -20);
            // Structural damage only affects objects.
            Hurt(victim, Structural, 50, origin: PlayerBody);
            // Lasers name the gun as the source, and not who is holding it.
            var gun = SEntMan.SpawnEntity("WeaponLaserCarbine", MapCoordinates.Nullspace);
            SEntMan.System<SharedTransformSystem>().SetParent(gun, PlayerBody);
            Hurt(victim, Blunt, 10, origin: gun);
            Hurt(secondVictim, Blunt, 7, origin: PlayerBody);
            Hurt(PlayerBody, Blunt, 5, origin: PlayerBody);

            var after = _sRecorder.TakeSample();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(after.Crew.DamageTaken[victimId] - takenBefore, Is.EqualTo(30).Within(0.01));
                Assert.That(before.Antags.Single().DamageDealt, Is.Empty);
                Assert.That(after.Antags.Single().DamageDealt.Keys, Is.EquivalentTo(new[] { victimId, secondId }));
                Assert.That(after.Antags.Single().DamageDealt[victimId], Is.EqualTo(30).Within(0.01));
                Assert.That(after.Antags.Single().DamageDealt[secondId], Is.EqualTo(7).Within(0.01));
                Assert.That(after.Antags.Single().DamageTaken - before.Antags.Single().DamageTaken, Is.EqualTo(5).Within(0.01));
                Assert.That(after.Crew.DamageTaken[traitorId], Is.EqualTo(after.Antags.Single().DamageTaken));
            }

            // The killing blow counts, but hitting the body afterwards doesn't.
            Hurt(victim, Blunt, 300, origin: PlayerBody);
            Assert.That(_sMobState.IsDead(victim));
            Hurt(victim, Blunt, 40, origin: PlayerBody);

            after = _sRecorder.TakeSample();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(after.Crew.DamageTaken[victimId] - takenBefore, Is.EqualTo(330).Within(0.01));
                Assert.That(after.Antags.Single().DamageDealt[victimId], Is.EqualTo(330).Within(0.01));
            }
        });
    }

    [Test]
    [EnsureCVar(Side.Server, typeof(CCVars), nameof(CCVars.RoundRecorderEnabled), true)]
    [Description("Checks that fire and poison are blamed on the nearest living antagonist.")]
    public async Task BlamesNearestAntag()
    {
        await StartRound(traitor: true);

        await Server.WaitAssertion(() =>
        {
            var xform = SEntMan.System<SharedTransformSystem>();
            var others = Server.PlayerMan.Sessions.Where(session => session != Pair.Player).ToList();
            var victim = others[0].AttachedEntity!.Value;
            var thief = others[1].AttachedEntity!.Value;
            Assert.That(_sMind.TryGetMind(PlayerBody, out var traitorMind, out _));
            Assert.That(_sMind.TryGetMind(victim, out var victimMind, out _));
            Assert.That(_sMind.TryGetMind(thief, out var thiefMind, out _));
            _sRole.MindAddRole(thiefMind, "MindRoleThief", silent: true);
            var victimId = SEntMan.GetNetEntity(victimMind).Id;

            var start = SEntMan.GetComponent<TransformComponent>(victim).Coordinates;
            xform.SetCoordinates(PlayerBody, start.Offset(new Vector2(3, 0)));
            xform.SetCoordinates(thief, start.Offset(new Vector2(1, 0)));

            Hurt(victim, Heat, 10);
            Hurt(victim, Poison, 5);
            // Nobody is blamed for suffocating, or for low pressure, which is part heat.
            Hurt(victim, Asphyxiation, 20);
            var lowPressure = new DamageSpecifier { DamageDict = { [Blunt] = 5, [Heat] = 1 } };
            _sDamageable.ChangeDamage(victim, lowPressure, ignoreResistances: true);
            // The source is known here, and it isn't a player.
            var spider = SEntMan.SpawnEntity("MobGiantSpiderTarantula", start);
            Hurt(victim, Poison, 5, origin: spider);
            Assert.That(GetAntag(thiefMind).DamageAssumed[victimId], Is.EqualTo(15).Within(0.01));
            Assert.That(GetAntag(traitorMind).DamageAssumed, Is.Empty);

            // An antagonist who is on fire doesn't count as hurting anyone.
            Hurt(thief, Heat, 10);
            Assert.That(GetAntag(thiefMind).DamageAssumed, Has.Count.EqualTo(1));
            Assert.That(GetAntag(traitorMind).DamageAssumed, Is.Empty);

            // The dead can't be blamed, so the next closest is.
            _sMobState.ChangeMobState(thief, MobState.Dead);
            Hurt(victim, Heat, 7);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetAntag(thiefMind).DamageAssumed[victimId], Is.EqualTo(15).Within(0.01));
                Assert.That(GetAntag(traitorMind).DamageAssumed[victimId], Is.EqualTo(7).Within(0.01));
                Assert.That(GetAntag(thiefMind).DamageDealt, Is.Empty);
                Assert.That(GetAntag(traitorMind).DamageDealt, Is.Empty);
            }
        });
    }

    [Test]
    [EnsureCVar(Side.Server, typeof(CCVars), nameof(CCVars.RoundRecorderEnabled), true)]
    [Description("Checks that a bomb from an uplink is traced back to its buyer, even if another antagonist is closer.")]
    public async Task TracesPurchasedBombs()
    {
        await StartRound(traitor: true);
        var map = await Pair.CreateTestMap();
        var explosion = SEntMan.System<ExplosionSystem>();
        EntityUid victim = default, traitorMind = default, thiefMind = default, purchased = default;
        var victimId = 0;

        await Server.WaitAssertion(() =>
        {
            var xform = SEntMan.System<SharedTransformSystem>();
            var others = Server.PlayerMan.Sessions.Where(session => session != Pair.Player).ToList();
            victim = others[0].AttachedEntity!.Value;
            var thief = others[1].AttachedEntity!.Value;
            Assert.That(_sMind.TryGetMind(PlayerBody, out traitorMind, out _));
            Assert.That(_sMind.TryGetMind(victim, out var victimMind, out _));
            Assert.That(_sMind.TryGetMind(thief, out thiefMind, out _));
            _sRole.MindAddRole(thiefMind, "MindRoleThief", silent: true);
            victimId = SEntMan.GetNetEntity(victimMind).Id;

            // The bombs come inside a bag, so this also checks that bundles are searched.
            var (uplink, store) = FindUplink(traitorMind);
            SEntMan.EventBus.RaiseLocalEvent(uplink, new StoreBuyListingMessage("UplinkC4Bundle", null) { Actor = PlayerBody });
            var bundle = store.BoughtEntities.Single(uid => SEntMan.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == "ClothingBackpackDuffelSyndicateC4tBundle");
            var contents = SEntMan.GetComponent<TransformComponent>(bundle).ChildEnumerator;
            Assert.That(contents.MoveNext(out purchased));

            xform.SetCoordinates(victim, map.GridCoords);
            xform.SetCoordinates(thief, map.GridCoords.Offset(new Vector2(30, 0)));
            xform.SetCoordinates(purchased, map.GridCoords);
            explosion.TriggerExplosive(purchased, totalIntensity: 5, maxIntensity: 5);
        });
        await RunTicksSync(30);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.Deleted(purchased));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetAntag(traitorMind).DamageDealt.GetValueOrDefault(victimId), Is.GreaterThan(0));
                Assert.That(GetAntag(traitorMind).DamageAssumed, Is.Empty);
                Assert.That(GetAntag(thiefMind).DamageAssumed, Is.Empty);
            }

            _sRejuvenate.PerformRejuvenate(victim);
            var unknown = SEntMan.SpawnEntity("C4", map.GridCoords);
            explosion.TriggerExplosive(unknown, totalIntensity: 5, maxIntensity: 5);
        });
        var dealt = 0f;
        await Server.WaitPost(() => dealt = GetAntag(traitorMind).DamageDealt[victimId]);
        await RunTicksSync(30);

        await Server.WaitAssertion(() =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetAntag(traitorMind).DamageDealt[victimId], Is.EqualTo(dealt));
                Assert.That(GetAntag(thiefMind).DamageAssumed.GetValueOrDefault(victimId), Is.GreaterThan(0));
            }
        });
    }

    [Test]
    [EnsureCVar(Side.Server, typeof(CCVars), nameof(CCVars.RoundRecorderEnabled), true)]
    [Description("Checks that a destroyed body counts as a death, but leaving a living one behind doesn't.")]
    public async Task TracksLostCrew()
    {
        await StartRound();

        await Server.WaitAssertion(() =>
        {
            Assert.That(_sMind.TryGetMind(PlayerBody, out var mindId, out var mind));
            var body = PlayerBody;
            var ghost = SEntMan.SpawnEntity("MobObserver", SEntMan.GetComponent<TransformComponent>(body).Coordinates);
            _sMind.TransferTo(mindId, ghost, ghostCheckOverride: true, mind: mind);

            var sample = _sRecorder.TakeSample();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sample.Crew.Total, Is.EqualTo(DummyPlayers + 1));
                Assert.That(sample.Crew.Alive, Is.EqualTo(DummyPlayers));
                Assert.That(sample.Crew.Left, Is.EqualTo(1));
                Assert.That(sample.Crew.DeadUnrevivable, Is.Zero);
                Assert.That(sample.Crew.Deaths, Is.Zero);
            }

            var victim = Server.PlayerMan.Sessions.First(session => session != Pair.Player).AttachedEntity!.Value;
            SEntMan.DeleteEntity(victim);

            // Taken twice to check that nobody is counted twice.
            _sRecorder.TakeSample();
            sample = _sRecorder.TakeSample();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sample.Crew.Alive, Is.EqualTo(DummyPlayers - 1));
                Assert.That(sample.Crew.Left, Is.EqualTo(1));
                Assert.That(sample.Crew.DeadUnrevivable, Is.EqualTo(1));
                Assert.That(sample.Crew.Deaths, Is.EqualTo(1));
            }
        });
    }

    [Test]
    [EnsureCVar(Side.Server, typeof(CCVars), nameof(CCVars.RoundRecorderEnabled), true)]
    [Description("Checks that crew who are made into a xenoborg stop counting as living crew.")]
    public async Task TracksCrewMadeIntoXenoborgs()
    {
        await StartRound();

        await Server.WaitAssertion(() =>
        {
            Assert.That(_sMind.TryGetMind(PlayerBody, out var mindId, out var mind));
            var xenoborg = SEntMan.SpawnEntity("XenoborgHeavy", SEntMan.GetComponent<TransformComponent>(PlayerBody).Coordinates);
            _sMind.TransferTo(mindId, xenoborg, mind: mind);

            var sample = _sRecorder.TakeSample();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sample.Crew.Alive, Is.EqualTo(DummyPlayers));
                Assert.That(sample.Crew.DeadUnrevivable, Is.EqualTo(1));
                Assert.That(sample.Silicons.Borgs, Is.Zero);
            }
        });
    }

    [Test]
    [EnsureCVar(Side.Server, typeof(CCVars), nameof(CCVars.RoundRecorderEnabled), true)]
    [Description("Checks that an ion storm isn't mistaken for a borg that was subverted by someone.")]
    public async Task TracksSubvertedBorgs()
    {
        await StartRound();

        await Server.WaitAssertion(() =>
        {
            Assert.That(_sMind.TryGetMind(PlayerBody, out var mindId, out var mind));
            var borg = SEntMan.SpawnEntity("BorgChassisSelectable", SEntMan.GetComponent<TransformComponent>(PlayerBody).Coordinates);
            _sMind.TransferTo(mindId, borg, mind: mind);

            var ev = new IonStormLawsEvent(new SiliconLawset());
            SEntMan.EventBus.RaiseLocalEvent(borg, ref ev);
            Assert.That(SEntMan.GetComponent<SiliconLawProviderComponent>(borg).Subverted);

            var silicons = _sRecorder.TakeSample().Silicons;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(silicons.Borgs, Is.EqualTo(1));
                Assert.That(silicons.BorgsSubverted, Is.Zero);
                Assert.That(silicons.BorgsIonStormed, Is.EqualTo(1));
            }

            SEntMan.EnsureComponent<EmaggedComponent>(borg).EmagType |= EmagType.Interaction;
            silicons = _sRecorder.TakeSample().Silicons;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(silicons.BorgsSubverted, Is.EqualTo(1));
                Assert.That(silicons.BorgsIonStormed, Is.Zero);
            }
        });
    }

    [Test]
    [EnsureCVar(Side.Server, typeof(CCVars), nameof(CCVars.RoundRecorderEnabled), true)]
    [Description("Checks that a singularity next to the station counts as on it, even with no floor underneath.")]
    public async Task TracksSingularityOverHole()
    {
        await StartRound();

        await Server.WaitAssertion(() =>
        {
            var grid = SEntMan.GetComponent<TransformComponent>(PlayerBody).GridUid!.Value;
            var bounds = SEntMan.System<EntityLookupSystem>().GetWorldAABB(grid);
            var map = SEntMan.GetComponent<TransformComponent>(grid).MapID;
            var beside = new MapCoordinates(bounds.TopRight + new Vector2(3, 0), map);
            var far = new MapCoordinates(bounds.TopRight + new Vector2(200, 0), map);
            SEntMan.SpawnEntity("Singularity", beside);
            SEntMan.SpawnEntity("Singularity", far);

            var samples = _sRecorder.TakeSample().Threats.Singularities;
            Assert.That(samples.Select(sample => sample.OnStation), Is.EquivalentTo(new[] { true, false }));
        });
    }

    [Test]
    [EnsureCVar(Side.Server, typeof(CCVars), nameof(CCVars.RoundRecorderEnabled), true)]
    [Description("Checks that stealth items bought from an uplink are tracked, even with no contraband label.")]
    public async Task TracksAntagItems()
    {
        await StartRound(traitor: true);

        await Server.WaitAssertion(() =>
        {
            Assert.That(_sMind.TryGetMind(PlayerBody, out var mind, out _));
            var (uplink, store) = FindUplink(mind);

            var before = _sRecorder.TakeSample().Antags.Single();
            Assert.That(before.BoughtItemsCarried, Is.Zero);

            // Nested inside something else, to check that bags are searched.
            var container = SEntMan.SpawnEntity("ClothingBackpack", SEntMan.GetComponent<TransformComponent>(PlayerBody).Coordinates);
            var xform = SEntMan.System<SharedTransformSystem>();
            var stealthItem = SEntMan.SpawnEntity("AgentIDCard", MapCoordinates.Nullspace);
            var labelledItem = SEntMan.SpawnEntity("Emag", MapCoordinates.Nullspace);
            var loose = SEntMan.SpawnEntity("Telecrystal5", MapCoordinates.Nullspace);
            foreach (var item in new[] { stealthItem, labelledItem, loose })
            {
                xform.SetParent(item, container);
            }

            xform.SetParent(container, PlayerBody);
            store.BoughtEntities.Add(stealthItem);

            var dropped = SEntMan.SpawnEntity("AgentIDCard", MapCoordinates.Nullspace);
            store.BoughtEntities.Add(dropped);

            var after = _sRecorder.TakeSample().Antags.Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(after.SyndicateItems - before.SyndicateItems, Is.EqualTo(1), "Only the emag has a syndicate label.");
                Assert.That(after.BoughtItemsCarried, Is.EqualTo(1));
                Assert.That(after.BoughtItemsElsewhere, Is.EqualTo(1));
                Assert.That(after.Telecrystals - before.Telecrystals, Is.EqualTo(5), $"Uplink: {SToPrettyString(uplink)}");
            }
        });
    }

    [Test]
    [EnsureCVar(Side.Server, typeof(CCVars), nameof(CCVars.RoundRecorderEnabled), true)]
    [Description("Checks that a singularity inside a containment field can be told apart from a loose one.")]
    public async Task TracksContainment()
    {
        await StartRound();
        var map = await Pair.CreateTestMap();

        await Server.WaitPost(() => SEntMan.SpawnEntity("Singularity", map.GridCoords));
        await RunTicksSync(2);
        await Server.WaitAssertion(() =>
        {
            var loose = _sRecorder.TakeSample().Threats.Singularities.Single();
            Assert.That(loose.Kind, Is.EqualTo("singularity"));
            Assert.That(loose.ContainedSides, Is.Zero);
        });

        await Server.WaitPost(() =>
        {
            foreach (var offset in new[] { new Vector2(0, 5), new Vector2(5, 0), new Vector2(0, -5), new Vector2(-5, 0) })
            {
                SEntMan.SpawnEntity("ContainmentField", map.MapCoords.Offset(offset));
            }
        });
        await RunTicksSync(2);
        await Server.WaitAssertion(() =>
        {
            var contained = _sRecorder.TakeSample().Threats.Singularities.Single();
            Assert.That(contained.ContainedSides, Is.EqualTo(4));
        });
    }

    [Test]
    [EnsureCVar(Side.Server, typeof(CCVars), nameof(CCVars.RoundRecorderEnabled), true)]
    [EnsureCVar(Side.Server, typeof(CCVars), nameof(CCVars.ReplayAutoRecord), true)]
    [EnsureCVar(Side.Server, typeof(CCVars), nameof(CCVars.ReplayAutoRecordName), "round_recorder_test.zip")]
    [EnsureCVar(Side.Server, typeof(CVars), nameof(CVars.ReplayServerRecordingEnabled), true)]
    [Description("Checks that the round's replay contains a full copy of the record.")]
    public async Task CopiesRecordIntoReplay()
    {
        await StartRound();
        Assert.That(_sReplay.IsRecording, Is.True);

        await Server.WaitPost(() => _sTicker.EndRound());
        await RunTicksSync(5);
        var text = ReadRecord();

        await Server.WaitPost(() => _sTicker.RestartRound());
        await RunTicksSync(25);
        await _sReplay.WaitWriteTasks();
        Assert.That(_sRecorder.RecordPath, Is.Null);

        var replayPath = new ResPath(Server.CfgMan.GetCVar(CVars.ReplayDirectory)).ToRootedPath() / "round_recorder_test.zip";
        // Read it all first, because streams from the test's virtual file system don't report their length correctly.
        using var zip = new ZipArchive(new MemoryStream(_sResource.UserData.ReadAllBytes(replayPath)), ZipArchiveMode.Read);
        var entry = zip.Entries.Single(entry => entry.Name == RoundRecorderSystem.ReplayFileName);
        using var reader = new StreamReader(entry.Open());
        Assert.That(await reader.ReadToEndAsync(), Is.EqualTo(text));
        Assert.That(Parse(text)[^1].GetProperty("type").GetString(), Is.EqualTo("end"));
    }

    private async Task StartRound(bool traitor = false)
    {
        Assert.That(_sTicker.RunLevel, Is.EqualTo(GameRunLevel.PreRoundLobby));
        await Server.AddDummySessions(DummyPlayers);
        await RunTicksSync(5);

        if (traitor)
            await Pair.SetAntagPreference(TraitorAntag, true);

        await Server.WaitPost(() =>
        {
            var rule = traitor ? _sTicker.AddGameRule(TraitorRule) : null;
            _sTicker.ToggleReadyAll(true);
            _sTicker.StartRound();

            // Skip the delay before traitors are picked.
            if (rule != null)
                _sTicker.StartGameRule(rule.Value!);
        });
        await RunTicksSync(10);
        Assert.That(_sTicker.RunLevel, Is.EqualTo(GameRunLevel.InRound));
    }

    private void Hurt(EntityUid target, ProtoId<DamageTypePrototype> type, FixedPoint2 amount, EntityUid? origin = null)
    {
        var damage = new DamageSpecifier(SProtoMan.Index(type), amount);
        _sDamageable.ChangeDamage(target, damage, ignoreResistances: true, origin: origin, ignoreGlobalModifiers: true);
    }

    private AntagSample GetAntag(EntityUid mind)
    {
        return _sRecorder.TakeSample().Antags.Single(antag => antag.Mind == SEntMan.GetNetEntity(mind).Id);
    }

    private (EntityUid Uid, StoreComponent Store) FindUplink(EntityUid mind)
    {
        var query = SEntMan.EntityQueryEnumerator<StoreComponent>();
        while (query.MoveNext(out var uid, out var store))
        {
            if (store.AccountOwner == mind)
                return (uid, store);
        }

        throw new AssertionException("The traitor has no uplink.");
    }

    private string ReadRecord()
    {
        Assert.That(_sRecorder.RecordPath, Is.Not.Null);
        return _sResource.UserData.ReadAllText(_sRecorder.RecordPath!.Value);
    }

    private static List<JsonElement> Parse(string text)
    {
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .ToList();
    }

    private static List<JsonElement> OfType(List<JsonElement> lines, string type)
    {
        return lines.Where(line => line.GetProperty("type").GetString() == type).ToList();
    }
}
