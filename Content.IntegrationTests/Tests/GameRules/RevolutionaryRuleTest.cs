#nullable enable
using Content.IntegrationTests.Fixtures;
using Content.IntegrationTests.Fixtures.Attributes;
using Content.Server.Bed.Cryostorage;
using Content.Server.Mind;
using Content.Server.Roles;
using Content.Shared.Bed.Cryostorage;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Systems;
using Content.Shared.Revolutionary.Components;
using Content.Shared.Roles.Components;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests.GameRules;

public sealed class RevolutionaryRuleTest : GameTest
{
    private static readonly EntProtoId MobHuman = "MobHuman";
    private static readonly EntProtoId CryogenicSleepUnit = "CryogenicSleepUnit";
    private static readonly EntProtoId MindRoleHeadRevolutionary = "MindRoleHeadRevolutionary";
    private static readonly EntProtoId MindRoleRevolutionary = "MindRoleRevolutionary";

    public override PoolSettings PoolSettings => new()
    {
        Connected = false,
    };

    [SidedDependency(Side.Server)] private CryostorageSystem _sCryostorage = null!;
    [SidedDependency(Side.Server)] private MindSystem _sMind = null!;
    [SidedDependency(Side.Server)] private MobStateSystem _sMobState = null!;
    [SidedDependency(Side.Server)] private RoleSystem _sRole = null!;
    [SidedDependency(Side.Server)] private SharedContainerSystem _sContainer = null!;

    [Test]
    [TestCase(true)]
    [TestCase(false)]
    [Description("Revolutionaries are deconverted once every head revolutionary is either dead or in cryostorage.")]
    public async Task TestHeadRevInCryostorageCountsAsLost(bool cryoFirst)
    {
        await CreateTestMap();

        EntityUid cryoHead = default;
        EntityUid killedHead = default;
        EntityUid convert = default;

        await Server.WaitAssertion(() =>
        {
            cryoHead = SpawnWithRole(MindRoleHeadRevolutionary);
            SEntMan.EnsureComponent<HeadRevolutionaryComponent>(cryoHead);
            killedHead = SpawnWithRole(MindRoleHeadRevolutionary);
            SEntMan.EnsureComponent<HeadRevolutionaryComponent>(killedHead);
            convert = SpawnWithRole(MindRoleRevolutionary);
            SEntMan.EnsureComponent<RevolutionaryComponent>(convert);
        });

        await Server.WaitAssertion(() =>
        {
            if (cryoFirst)
                EnterCryostorage(cryoHead);
            else
                _sMobState.ChangeMobState(killedHead, MobState.Dead);
        });
        await RunTicksSync(5);

        await Server.WaitAssertion(() =>
        {
            Assert.That(IsRevolutionary(convert), "The revolution ended with a head revolutionary still in play.");

            if (cryoFirst)
                _sMobState.ChangeMobState(killedHead, MobState.Dead);
            else
                EnterCryostorage(cryoHead);
        });
        await RunTicksSync(5);

        await Server.WaitAssertion(() =>
        {
            Assert.That(IsRevolutionary(convert), Is.False, "The revolution carried on without a head revolutionary.");
        });
    }

    private EntityUid SpawnWithRole(EntProtoId role)
    {
        var body = SSpawnAtPosition(MobHuman, TestMap!.GridCoords);
        var mind = _sMind.CreateMind(null);
        _sMind.TransferTo(mind.Owner, body);
        _sRole.MindAddRole(mind.Owner, role, silent: true);
        return body;
    }

    private bool IsRevolutionary(EntityUid body)
    {
        var hasRole = _sRole.MindHasRole<RevolutionaryRoleComponent>(_sMind.GetMind(body)!.Value);
        Assert.That(SEntMan.HasComponent<RevolutionaryComponent>(body), Is.EqualTo(hasRole));
        return hasRole;
    }

    private void EnterCryostorage(EntityUid body)
    {
        var unit = SSpawnAtPosition(CryogenicSleepUnit, TestMap!.GridCoords);
        var container = _sContainer.GetContainer(unit, SComp<CryostorageComponent>(unit).ContainerId);
        Assert.That(_sContainer.Insert(body, container), "Could not insert the body into cryostorage.");

        // Skip the grace period.
        _sCryostorage.HandleEnterCryostorage((body, SComp<CryostorageContainedComponent>(body)), null);
        Assert.That(_sCryostorage.IsInPausedMap(body));
    }
}
