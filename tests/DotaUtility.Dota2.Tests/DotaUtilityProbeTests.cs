using System.Buffers.Binary;
using System.Numerics;
using DotaUtility.Domain;
using DotaUtility.Memory;

namespace DotaUtility.Dota2.Tests;

public sealed class DotaUtilityProbeTests
{
    [Fact]
    public async Task ProbeAsync_UsesEnemyTeamNpcVisibilityBitmapWhenLegacyMaskIsZero()
    {
        var memory = new FakeProcessMemoryAccessor();
        var offsets = DotaOffsets.Current;
        var addresses = SeedScenario(
            memory,
            offsets,
            enemyCanSeeHero: true,
            legacyVisibilityMask: 0);
        var probe = new DotaUtilityProbe(
            memory,
            new FixedAddressResolver(addresses),
            offsets);

        var snapshot = await probe.ProbeAsync(CancellationToken.None);

        Assert.Equal(VisibilityState.Visible, snapshot.State);
        Assert.True(snapshot.IsAttached);
        Assert.Equal(1337, snapshot.ProcessId);
        Assert.Equal(2, snapshot.LocalTeam);
        Assert.Equal(3, snapshot.EnemyTeam);
        Assert.Equal(0, snapshot.RawVisibilityMask);
        Assert.Equal(0x6000UL, snapshot.HeroAddress);
        Assert.Equal(5, snapshot.LocalPlayerId);
        Assert.Contains("enemy-team NPC visibility bitmap", snapshot.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("visible", snapshot.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProbeAsync_UsesEnemyTeamNpcVisibilityBitmapWhenLegacyMaskClaimsVisible()
    {
        var memory = new FakeProcessMemoryAccessor();
        var offsets = DotaOffsets.Current;
        var addresses = SeedScenario(
            memory,
            offsets,
            enemyCanSeeHero: false,
            legacyVisibilityMask: 1 << 3);
        var probe = new DotaUtilityProbe(
            memory,
            new FixedAddressResolver(addresses),
            offsets);

        var snapshot = await probe.ProbeAsync(CancellationToken.None);

        Assert.Equal(VisibilityState.Hidden, snapshot.State);
        Assert.Equal(3, snapshot.EnemyTeam);
        Assert.Equal(1 << 3, snapshot.RawVisibilityMask);
        Assert.Contains("enemy-team NPC visibility bitmap", snapshot.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("hidden", snapshot.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProbeAsync_ReturnsUnknownWhenEnemyTeamDataIsUnavailable()
    {
        var memory = new FakeProcessMemoryAccessor();
        var offsets = DotaOffsets.Current;
        var addresses = SeedScenario(
            memory,
            offsets,
            enemyCanSeeHero: true,
            legacyVisibilityMask: 1 << 3);

        memory.Write(
            addresses.TeamDataHandleArrayAddress + (3UL * sizeof(uint)),
            uint.MaxValue);

        var probe = new DotaUtilityProbe(
            memory,
            new FixedAddressResolver(addresses),
            offsets);

        var snapshot = await probe.ProbeAsync(CancellationToken.None);

        Assert.Equal(VisibilityState.Unknown, snapshot.State);
        Assert.Equal(1 << 3, snapshot.RawVisibilityMask);
        Assert.Contains("team 3 visibility data", snapshot.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true, 0x0C, VisibilityState.Visible)]
    [InlineData(false, 0x04, VisibilityState.Hidden)]
    public async Task ProbeAsync_UsesLocalServerHeroVisibilityMaskWhenClientEnemyTeamDataIsUnavailable(
        bool enemyCanSeeHero,
        int serverMask,
        VisibilityState expectedState)
    {
        var memory = new FakeProcessMemoryAccessor();
        var offsets = DotaOffsets.Current;
        var addresses = SeedScenario(
            memory,
            offsets,
            enemyCanSeeHero: enemyCanSeeHero,
            legacyVisibilityMask: 0);

        memory.Write(
            addresses.TeamDataHandleArrayAddress + (3UL * sizeof(uint)),
            uint.MaxValue);

        const ulong serverBase = 0x10_0000;
        const int serverSize = 0x2000;
        const ulong serverEntitySystemGlobal = serverBase + 0x500;
        const ulong serverEntitySystem = 0x20_0000;
        const ulong serverChunk = 0x21_0000;
        const ulong serverHero = 0x22_0000;
        const int heroIndex = 33;
        const uint serverHeroHandle = 0x0002_8021;

        var serverBytes = new byte[serverSize];
        // 48 89 0D [disp32] E9 00 00 00 00 CC
        const int patternOffset = 0x100;
        serverBytes[patternOffset + 0] = 0x48;
        serverBytes[patternOffset + 1] = 0x89;
        serverBytes[patternOffset + 2] = 0x0D;
        var disp = checked((int)((long)serverEntitySystemGlobal - (long)(serverBase + patternOffset + 7)));
        BinaryPrimitives.WriteInt32LittleEndian(serverBytes.AsSpan(patternOffset + 3, 4), disp);
        serverBytes[patternOffset + 7] = 0xE9;
        serverBytes[patternOffset + 12] = 0xCC;

        memory.WriteBytes(serverBase, serverBytes);
        memory.AddModule(new ProcessModuleSnapshot("server.dll", @"C:\dota\server.dll", serverBase, serverSize));
        memory.Write(serverEntitySystemGlobal, serverEntitySystem);
        memory.Write(serverEntitySystem + (ulong)offsets.EntityListFirstChunkOffset, serverChunk);

        var serverHeroIdentity = serverChunk + (ulong)(heroIndex * offsets.EntityListEntryStride);
        memory.Write(serverHeroIdentity, serverHero);
        memory.Write(serverHeroIdentity + (ulong)offsets.EntityIdentityHandle, serverHeroHandle);
        memory.Write(serverHero + (ulong)offsets.EntityInstanceIdentity, serverHeroIdentity);
        memory.Write(serverHero + (ulong)offsets.ServerBaseEntityTeamNumber, (byte)2);
        memory.Write(serverHero + (ulong)offsets.ServerBaseModelEntityTeamVisibilityBitmask, serverMask);

        var probe = new DotaUtilityProbe(
            memory,
            new FixedAddressResolver(addresses),
            offsets);

        var snapshot = await probe.ProbeAsync(CancellationToken.None);

        Assert.Equal(expectedState, snapshot.State);
        Assert.Equal(serverMask, snapshot.RawVisibilityMask);
        Assert.Contains("Local-host server entity #33", snapshot.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false, VisibilityState.Hidden)]
    [InlineData(true, VisibilityState.Visible)]
    public async Task ProbeAsync_UsesClientOnlineVisibilityWhenEnemyTeamDataAndServerAreUnavailable(
        bool enemyUnitWithinVisionRange,
        VisibilityState expectedState)
    {
        var memory = new FakeProcessMemoryAccessor();
        var offsets = DotaOffsets.Current;
        var addresses = SeedScenario(
            memory,
            offsets,
            enemyCanSeeHero: false,
            legacyVisibilityMask: 0);

        // Enemy team data is unavailable in non-host online matches.
        memory.Write(
            addresses.TeamDataHandleArrayAddress + (3UL * sizeof(uint)),
            uint.MaxValue);

        const ulong chunk = 0x4000;
        const ulong hero = 0x6000;
        const ulong ownTeamData = 0x7800;
        const int ownTeamDataIndex = 56;
        const uint ownTeamDataHandle = 0x0001_8038;
        const ulong enemyHero = 0x8000;
        const ulong enemySceneNode = 0x8800;
        const int enemyHeroIndex = 70;
        const uint enemyHeroHandle = 0x0001_8046;

        // Populate local hero modifier manager header (owner == hero) and state fields.
        var manager = hero + (ulong)offsets.BaseNpcModifierManager;
        memory.Write(manager + 0x08, hero);
        memory.Write(manager + 0x10, 0);
        memory.Write(manager + 0x18, 0UL);
        memory.Write(manager + 0x20, 0);
        memory.Write(manager + 0x37A, ushort.MaxValue);
        memory.Write(manager + 0x37C, ushort.MaxValue);
        memory.Write(manager + 0x380, (ushort)0x0008);
        memory.Write(manager + 0x382, (ushort)0x0008);
        memory.Write(manager + 0x384, (ushort)0);
        memory.Write(manager + 0x386, (ushort)0);
        memory.Write(hero + (ulong)offsets.BaseEntityLifeState, (byte)0);
        memory.Write(hero + (ulong)offsets.BaseNpcInvisibilityLevel, 0f);
        memory.Write(hero + (ulong)offsets.BaseNpcUnitState64, 0UL);

        // Populate own-team C_DOTA_DataNonSpectator (team 2) and its 256-word NPC visible bitmap.
        var ownTeamIdentity = chunk + (ulong)(ownTeamDataIndex * offsets.EntityListEntryStride);
        memory.Write(ownTeamIdentity, ownTeamData);
        memory.Write(ownTeamIdentity + (ulong)offsets.EntityIdentityHandle, ownTeamDataHandle);
        memory.Write(ownTeamData + (ulong)offsets.EntityInstanceIdentity, ownTeamIdentity);
        memory.Write(ownTeamData + (ulong)offsets.BaseEntityTeamNumber, (byte)2);
        memory.Write(addresses.TeamDataHandleArrayAddress + (2UL * sizeof(uint)), ownTeamDataHandle);
        memory.WriteBytes(ownTeamData + (ulong)offsets.DataNonSpectatorNpcVisibleState, new byte[256 * sizeof(ulong)]);

        if (enemyUnitWithinVisionRange)
        {
            var enemyIdentity = chunk + (ulong)(enemyHeroIndex * offsets.EntityListEntryStride);
            memory.Write(enemyIdentity, enemyHero);
            memory.Write(enemyIdentity + (ulong)offsets.EntityIdentityHandle, enemyHeroHandle);
            memory.Write(enemyHero + (ulong)offsets.EntityInstanceIdentity, enemyIdentity);
            memory.Write(enemyHero + (ulong)offsets.BaseEntityTeamNumber, (byte)3);
            memory.Write(enemyHero + (ulong)offsets.BaseEntityLifeState, (byte)0);
            memory.Write(enemyHero + (ulong)offsets.BaseEntityGameSceneNode, enemySceneNode);
            memory.Write(enemySceneNode + (ulong)offsets.GameSceneNodeAbsOrigin, new Vector3(1200f, 0f, 0f));
            memory.Write(enemyHero + (ulong)offsets.BaseNpcDayTimeVisionRange, 1800);
            memory.Write(enemyHero + (ulong)offsets.BaseNpcNightTimeVisionRange, 800);

            var wordIndex = enemyHeroIndex / 64;
            var bitMask = 1UL << (enemyHeroIndex % 64);
            memory.Write(
                ownTeamData + (ulong)offsets.DataNonSpectatorNpcVisibleState + (ulong)(wordIndex * sizeof(ulong)),
                bitMask);
        }

        var probe = new DotaUtilityProbe(
            memory,
            new FixedAddressResolver(addresses),
            offsets);

        var snapshot = await probe.ProbeAsync(CancellationToken.None);

        Assert.Equal(expectedState, snapshot.State);
        Assert.Contains("Client online visibility", snapshot.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProbeAsync_ReturnsDisconnectedUnknownWhenDotaIsNotRunning()
    {
        var memory = new FakeProcessMemoryAccessor { AttachSucceeds = false };
        var probe = new DotaUtilityProbe(
            memory,
            new FixedAddressResolver(
                new DotaResolvedAddresses(
                    0x1000,
                    0x1100,
                    0x1200,
                    0x1300)),
            DotaOffsets.Current);

        var snapshot = await probe.ProbeAsync(CancellationToken.None);

        Assert.Equal(VisibilityState.Unknown, snapshot.State);
        Assert.False(snapshot.IsAttached);
        Assert.Contains("dota2", snapshot.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProbeAsync_ReturnsAttachedUnknownWhenNoAssignedHeroCanBeResolved()
    {
        var memory = new FakeProcessMemoryAccessor();
        memory.TryAttach(1337);
        const ulong entitySystemGlobal = 0x1000;
        const ulong networkClientGlobal = 0x1100;
        const ulong teamDataHandleArray = 0x1200;
        memory.Write(entitySystemGlobal, 0x2000UL);
        memory.Write(networkClientGlobal, 0x3000UL);
        memory.Write(
            0x3000UL + (ulong)DotaOffsets.Current.NetworkGameClientLocalPlayer,
            5);

        var probe = new DotaUtilityProbe(
            memory,
            new FixedAddressResolver(
                new DotaResolvedAddresses(
                    entitySystemGlobal,
                    networkClientGlobal,
                    teamDataHandleArray,
                    0x1300)),
            DotaOffsets.Current);

        var snapshot = await probe.ProbeAsync(CancellationToken.None);

        Assert.Equal(VisibilityState.Unknown, snapshot.State);
        Assert.True(snapshot.IsAttached);
        Assert.Contains("controller", snapshot.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProbeAsync_TracksDormantHighIndexEnemyHeroViaParticleTelemetryWithoutFreezingAtOldVisiblePosition()
    {
        var memory = new FakeProcessMemoryAccessor();
        var offsets = DotaOffsets.Current;
        var addresses = SeedScenario(
            memory,
            offsets,
            enemyCanSeeHero: false,
            legacyVisibilityMask: 0);

        const ulong entitySystem = 0x2000;
        const ulong chunk2 = 0x30_0000;
        const int enemyHeroIndex = 1200; // chunk 2 (> 1024)
        const uint enemyHeroHandle = 0x0001_8000u | (uint)enemyHeroIndex;
        const ulong enemyHero = 0x32_0000;
        const ulong enemySceneNode = 0x32_1000;
        const ulong heroNameAddress = 0x32_2000;
        const ulong particleArray = 0x33_0000;
        const ulong particleEffect = 0x33_1000;

        // Register chunk 2 in entitySystem.
        var chunk2Slot = entitySystem
            + (ulong)offsets.EntityListFirstChunkOffset
            + (ulong)(2 * offsets.EntityListChunkPointerStride);
        memory.Write(chunk2Slot, chunk2);

        var withinChunk = enemyHeroIndex & offsets.EntityListChunkMask;
        var enemyIdentity = chunk2 + (ulong)(withinChunk * offsets.EntityListEntryStride);
        memory.Write(enemyIdentity, enemyHero);
        memory.Write(enemyIdentity + (ulong)offsets.EntityIdentityHandle, enemyHeroHandle);
        memory.Write(enemyIdentity + 0x20, heroNameAddress);
        memory.Write(enemyIdentity + 0x30, 0x1000u); // Initially visible (non-dormant)

        var nameBytes = new byte[96];
        System.Text.Encoding.ASCII.GetBytes("npc_dota_hero_pudge", nameBytes);
        memory.WriteBytes(heroNameAddress, nameBytes);

        memory.Write(enemyHero + (ulong)offsets.EntityInstanceIdentity, enemyIdentity);
        memory.Write(enemyHero + (ulong)offsets.BaseEntityTeamNumber, (byte)3);
        memory.Write(enemyHero + (ulong)offsets.BaseEntityLifeState, (byte)0);
        memory.Write(enemyHero + (ulong)offsets.BaseEntityGameSceneNode, enemySceneNode);
        memory.Write(enemySceneNode + (ulong)offsets.GameSceneNodeAbsOrigin, new Vector3(1000f, 1200f, 128f));

        var probe = new DotaUtilityProbe(
            memory,
            new FixedAddressResolver(addresses),
            offsets);

        // 1. First poll while enemy hero is visible at (1000, 1200).
        var visibleSnapshot = await probe.ProbeAsync(CancellationToken.None);
        Assert.NotNull(visibleSnapshot.EnemyHeroes);
        var marker1 = Assert.Single(visibleSnapshot.EnemyHeroes);
        Assert.Equal(enemyHeroIndex, marker1.EntityIndex);
        Assert.Equal("npc_dota_hero_pudge", marker1.HeroName);
        Assert.Equal(1000f, marker1.WorldX);
        Assert.Equal(1200f, marker1.WorldY);
        Assert.True(marker1.IsLive);

        // 2. Enemy hero enters Fog of War (EF_DORMANT = 0x80 set); sceneNode remains frozen at (1000, 1200),
        //    while a Fog-of-War particle spawns on the hero at (-2450, 3150).
        memory.Write(enemyIdentity + 0x30, 0x1080u);
        memory.Write(enemyHero + 0x578, 1);
        memory.Write(enemyHero + 0x580, particleArray);
        memory.Write(particleArray + 0x18, particleEffect);
        memory.Write(particleEffect + 0x40, new Vector3(-2450f, 3150f, 128f));

        var fowSnapshot1 = await probe.ProbeAsync(CancellationToken.None);
        Assert.NotNull(fowSnapshot1.EnemyHeroes);
        var marker2 = Assert.Single(fowSnapshot1.EnemyHeroes);
        Assert.Equal(-2450f, marker2.WorldX);
        Assert.Equal(3150f, marker2.WorldY);
        Assert.False(marker2.IsVisibleToLocalTeam);

        // 3. Subsequent poll in Fog of War with no new particle change: marker must NOT revert to frozen sceneNode (1000, 1200).
        var fowSnapshot2 = await probe.ProbeAsync(CancellationToken.None);
        Assert.NotNull(fowSnapshot2.EnemyHeroes);
        var marker3 = Assert.Single(fowSnapshot2.EnemyHeroes);
        Assert.Equal(-2450f, marker3.WorldX);
        Assert.Equal(3150f, marker3.WorldY);
        Assert.False(marker3.IsVisibleToLocalTeam);
    }

    [Fact]
    public async Task ProbeAsync_DetectsEnemyTeleportSourceAndDestination_AndUpdatesDormantHeroOnCompletion()
    {
        using var memory = new FakeProcessMemoryAccessor();
        var offsets = DotaOffsets.Current;
        var resolved = SeedScenario(memory, offsets, enemyCanSeeHero: false, legacyVisibilityMask: 0);

        const ulong clientBase = 0x100_0000;
        memory.AddModule(new DotaUtility.Memory.ProcessModuleSnapshot("client.dll", @"C:\dota\client.dll", clientBase, 0x700_0000));

        const int enemyIndex = 40;
        const uint enemyHandle = 0x0001_8028;
        const ulong chunk = 0x4000;
        const ulong enemyHero = 0x9000;
        const ulong enemySceneNode = 0x9800;
        const ulong enemyNamePtr = 0x9900;

        var enemyIdentity = chunk + (ulong)(enemyIndex * offsets.EntityListEntryStride);
        memory.Write(enemyIdentity, enemyHero);
        memory.Write(enemyIdentity + (ulong)offsets.EntityIdentityHandle, enemyHandle);
        memory.Write(enemyIdentity + 0x18, enemyNamePtr);
        memory.Write(enemyIdentity + 0x30, 0x1080u); // Dormant in Fog of War
        WriteNullTerminatedAscii(memory, enemyNamePtr, "npc_dota_hero_invoker", 96);

        memory.Write(enemyHero + (ulong)offsets.EntityInstanceIdentity, enemyIdentity);
        memory.Write(enemyHero + (ulong)offsets.BaseEntityTeamNumber, (byte)3);
        memory.Write(enemyHero + (ulong)offsets.BaseEntityLifeState, (byte)0);
        memory.Write(enemyHero + (ulong)offsets.BaseEntityGameSceneNode, enemySceneNode);
        memory.Write(enemySceneNode + (ulong)offsets.GameSceneNodeAbsOrigin, new Vector3(5000f, 5200f, 256f));

        // Seed CDOTA_ParticleManager with a teleport_start (Source) and teleport_end (Destination) particle pair
        const ulong pmPtr = 0x20_0000;
        const ulong pmListArray = 0x20_1000;
        const ulong tpStartEntry = 0x20_2000;
        const ulong tpStartNpe = 0x20_3000;
        const ulong tpStartCol = 0x20_4000;
        const ulong tpStartDef = 0x20_4100;
        const ulong tpStartNameWrap = 0x20_4200;
        const ulong tpStartNameStr = 0x20_4300;

        const ulong tpEndEntry = 0x20_5000;
        const ulong tpEndNpe = 0x20_6000;
        const ulong tpEndCol = 0x20_7000;
        const ulong tpEndDef = 0x20_7100;
        const ulong tpEndNameWrap = 0x20_7200;
        const ulong tpEndNameStr = 0x20_7300;

        memory.Write(clientBase + 0x0640_75B8UL, pmPtr);
        memory.Write(pmPtr + 0x98UL, 2);
        memory.Write(pmPtr + 0xA0UL, pmListArray);
        memory.Write(pmListArray + 0x00, tpStartEntry);
        memory.Write(pmListArray + 0x08, tpEndEntry);

        // Seed allied player controller at entity index 5 to ensure unattached world handle 0x01000005 (idx=5) is never misidentified as allied!
        const ulong allyCtrl5 = 0x5500;
        var allyCtrl5Identity = chunk + (ulong)(5 * offsets.EntityListEntryStride);
        memory.Write(allyCtrl5Identity, allyCtrl5);
        memory.Write(allyCtrl5Identity + (ulong)offsets.EntityIdentityHandle, 0x0001_0005u);
        memory.Write(allyCtrl5 + (ulong)offsets.EntityInstanceIdentity, allyCtrl5Identity);
        memory.Write(allyCtrl5 + (ulong)offsets.BaseEntityTeamNumber, (byte)2);
        memory.Write(allyCtrl5 + (ulong)offsets.PlayerControllerAssignedHero, 0x0001_8022u);

        // teleport_start (linked to enemyHandle at (-6100, -5800, 128))
        memory.Write(tpStartEntry + 0x10UL, tpStartNpe);
        memory.Write(tpStartNpe + 0x50UL, enemyHandle);
        memory.Write(tpStartNpe + 0x20, tpStartCol);
        memory.Write(tpStartNpe + 0x40, new Vector3(-6100f, -5800f, 128f));
        memory.Write(tpStartCol + 0x18, tpStartDef);
        memory.Write(tpStartDef + 0x08, tpStartNameWrap);
        memory.Write(tpStartNameWrap + 0x00, tpStartNameStr);
        WriteNullTerminatedAscii(memory, tpStartNameStr, "particles/items2_fx/teleport_start.vpcf", 160);

        // teleport_end (in live Dota 2: handle is 0x01000005, sortOrigin at +0x40 is SOURCE, and ControlPoint[0] at col+0x1D0->+0x60 is DESTINATION!)
        const ulong tpEndCp0 = 0x20_7800;
        memory.Write(tpEndEntry + 0x10UL, tpEndNpe);
        memory.Write(tpEndNpe + 0x50UL, 0x0100_0005u);
        memory.Write(tpEndNpe + 0x20, tpEndCol);
        memory.Write(tpEndNpe + 0x40, new Vector3(-6100f, -5800f, 128f));
        memory.Write(tpEndNpe + 0x7C, new Vector3(900f, -1700f, 100f));
        memory.Write(tpEndNpe + 0x88, new Vector3(1500f, -1100f, 156f));
        memory.Write(tpEndCol + 0x18, tpEndDef);
        memory.Write(tpEndCol + 0x1D0, tpEndCp0);
        memory.Write(tpEndCp0 + 0x60, new Vector3(1200f, -1400f, 128f));
        memory.Write(tpEndDef + 0x08, tpEndNameWrap);
        memory.Write(tpEndNameWrap + 0x00, tpEndNameStr);
        WriteNullTerminatedAscii(memory, tpEndNameStr, "particles/items2_fx/teleport_end.vpcf", 160);

        var probe = new DotaUtilityProbe(
            memory,
            new FixedAddressResolver(resolved),
            offsets);

        var activeTpSnapshot = await probe.ProbeAsync(CancellationToken.None);
        Assert.NotNull(activeTpSnapshot.EnemyTeleports);
        Assert.Equal(2, activeTpSnapshot.EnemyTeleports.Count);

        var sourceTp = Assert.Single(activeTpSnapshot.EnemyTeleports, t => !t.IsDestination);
        var destTp = Assert.Single(activeTpSnapshot.EnemyTeleports, t => t.IsDestination);
        Assert.Equal("npc_dota_hero_invoker", sourceTp.HeroName);
        Assert.Equal("npc_dota_hero_invoker", destTp.HeroName);
        Assert.Equal(-6100f, sourceTp.WorldX);
        Assert.Equal(-5800f, sourceTp.WorldY);
        Assert.Equal(1200f, destTp.WorldX);
        Assert.Equal(-1400f, destTp.WorldY);

        // Now teleport completes (particle list count becomes 0); dormant hero position updates!
        memory.Write(pmPtr + 0x98UL, 0);
        var postTpSnapshot = await probe.ProbeAsync(CancellationToken.None);
        Assert.NotNull(postTpSnapshot.EnemyHeroes);
        var postHero = Assert.Single(postTpSnapshot.EnemyHeroes);
        Assert.Equal("npc_dota_hero_invoker", postHero.HeroName);
    }

    [Fact]
    public async Task ProbeAsync_ExposesEnemyObserverAndSentryWardMarkers_AtExactWorldCoordinates()
    {
        using var memory = new FakeProcessMemoryAccessor();
        var offsets = DotaOffsets.Current;
        var resolved = SeedScenario(
            memory,
            offsets,
            enemyCanSeeHero: false,
            legacyVisibilityMask: 0);

        const ulong chunk = 0x4000;
        const int obsWardIndex = 70;
        const ulong obsWardEntity = 0x9100;
        const ulong obsWardSceneNode = 0x9200;
        const ulong obsWardNamePtr = 0x9300;
        const uint obsWardHandle = 0x0001_8046;

        const int senWardIndex = 72;
        const ulong senWardEntity = 0x9400;
        const ulong senWardSceneNode = 0x9500;
        const ulong senWardNamePtr = 0x9600;
        const uint senWardHandle = 0x0001_8048;

        // Seed enemy Observer Ward at (-2150, 1420, 384)
        var obsIdentity = chunk + (ulong)(obsWardIndex * offsets.EntityListEntryStride);
        memory.Write(obsIdentity, obsWardEntity);
        memory.Write(obsIdentity + 0x18, obsWardNamePtr);
        memory.Write(obsIdentity + 0x30, 0u);
        memory.Write(obsIdentity + (ulong)offsets.EntityIdentityHandle, obsWardHandle);
        WriteNullTerminatedAscii(memory, obsWardNamePtr, "npc_dota_observer_wards", 96);

        memory.Write(obsWardEntity + (ulong)offsets.EntityInstanceIdentity, obsIdentity);
        memory.Write(obsWardEntity + (ulong)offsets.BaseEntityTeamNumber, (byte)3);
        memory.Write(obsWardEntity + (ulong)offsets.BaseEntityLifeState, (byte)0);
        memory.Write(obsWardEntity + (ulong)offsets.BaseEntityGameSceneNode, obsWardSceneNode);
        memory.Write(obsWardSceneNode + (ulong)offsets.GameSceneNodeAbsOrigin, new Vector3(-2150f, 1420f, 384f));

        // Seed enemy Sentry Ward at (3120, -1840, 256)
        var senIdentity = chunk + (ulong)(senWardIndex * offsets.EntityListEntryStride);
        memory.Write(senIdentity, senWardEntity);
        memory.Write(senIdentity + 0x18, senWardNamePtr);
        memory.Write(senIdentity + 0x30, 0u);
        memory.Write(senIdentity + (ulong)offsets.EntityIdentityHandle, senWardHandle);
        WriteNullTerminatedAscii(memory, senWardNamePtr, "npc_dota_sentry_wards", 96);

        memory.Write(senWardEntity + (ulong)offsets.EntityInstanceIdentity, senIdentity);
        memory.Write(senWardEntity + (ulong)offsets.BaseEntityTeamNumber, (byte)3);
        memory.Write(senWardEntity + (ulong)offsets.BaseEntityLifeState, (byte)0);
        memory.Write(senWardEntity + (ulong)offsets.BaseEntityGameSceneNode, senWardSceneNode);
        memory.Write(senWardSceneNode + (ulong)offsets.GameSceneNodeAbsOrigin, new Vector3(3120f, -1840f, 256f));

        var probe = new DotaUtilityProbe(
            memory,
            new FixedAddressResolver(resolved),
            offsets);

        var snapshot = await probe.ProbeAsync(CancellationToken.None);
        Assert.NotNull(snapshot.EnemyWards);
        Assert.Equal(2, snapshot.EnemyWards.Count);

        var obsMarker = Assert.Single(snapshot.EnemyWards, w => !w.IsSentry);
        Assert.Equal(-2150f, obsMarker.WorldX);
        Assert.Equal(1420f, obsMarker.WorldY);
        Assert.Equal(384f, obsMarker.WorldZ);
        Assert.Equal(1600f, obsMarker.Radius);

        var senMarker = Assert.Single(snapshot.EnemyWards, w => w.IsSentry);
        Assert.Equal(3120f, senMarker.WorldX);
        Assert.Equal(-1840f, senMarker.WorldY);
        Assert.Equal(256f, senMarker.WorldZ);
        Assert.Equal(1050f, senMarker.Radius);
    }

    [Fact]
    public async Task ProbeAsync_DetectsUndewardedEnemySentryTrueSight_AndDormantEnemyWardsInClientOnlineMode()
    {
        using var memory = new FakeProcessMemoryAccessor();
        var offsets = DotaOffsets.Current;
        var addresses = SeedScenario(
            memory,
            offsets,
            enemyCanSeeHero: false,
            legacyVisibilityMask: 0);

        // Online mode: enemy team data is unavailable.
        memory.Write(addresses.TeamDataHandleArrayAddress + (3UL * sizeof(uint)), uint.MaxValue);

        const ulong chunk = 0x4000;
        const ulong hero = 0x6000;
        const ulong ownTeamData = 0x7800;
        const int ownTeamDataIndex = 56;
        const uint ownTeamDataHandle = 0x0001_8038;

        // Populate own-team C_DOTA_DataNonSpectator (team 2) with an empty visible-NPC bitmap (inBm == False).
        var ownTeamIdentity = chunk + (ulong)(ownTeamDataIndex * offsets.EntityListEntryStride);
        memory.Write(ownTeamIdentity, ownTeamData);
        memory.Write(ownTeamIdentity + (ulong)offsets.EntityIdentityHandle, ownTeamDataHandle);
        memory.Write(ownTeamData + (ulong)offsets.EntityInstanceIdentity, ownTeamIdentity);
        memory.Write(ownTeamData + (ulong)offsets.BaseEntityTeamNumber, (byte)2);
        memory.Write(addresses.TeamDataHandleArrayAddress + (2UL * sizeof(uint)), ownTeamDataHandle);
        memory.WriteBytes(ownTeamData + (ulong)offsets.DataNonSpectatorNpcVisibleState, new byte[256 * sizeof(ulong)]);

        // Local hero is invisible (Riki) and receives modifier_truesight from an un-dewarded enemy Sentry Ward
        // in Fog of War (casterHandle = 0xFFFFFFFF, cachedTeam = 0).
        var manager = hero + (ulong)offsets.BaseNpcModifierManager;
        const ulong modArray = 0x6A00;
        const ulong buffAddr = 0x6B00;
        const ulong buffNamePtr = 0x6C00;
        memory.Write(manager + 0x08, hero);
        memory.Write(manager + 0x10, 1);
        memory.Write(manager + 0x18, modArray);
        memory.Write(manager + 0x20, 4);
        memory.Write(modArray, buffAddr);
        memory.WriteBytes(buffAddr, new byte[0xA0]);
        memory.Write(buffAddr + 0x28, buffNamePtr);
        memory.Write(buffAddr + 0x30, manager);
        memory.Write(buffAddr + 0x68, uint.MaxValue); // casterHandle = 0xFFFFFFFF (un-dewarded ward in FoW)
        memory.Write(buffAddr + 0x94, 0); // cachedTeam = 0 (DOTA_TEAM_NOTEAM)
        WriteNullTerminatedAscii(memory, buffNamePtr, "modifier_truesight", 96);

        memory.Write(hero + (ulong)offsets.BaseEntityLifeState, (byte)0);
        memory.Write(hero + (ulong)offsets.BaseNpcInvisibilityLevel, 1.0f);
        memory.Write(hero + (ulong)offsets.BaseNpcUnitState64, 1UL << 7); // MODIFIER_STATE_INVISIBLE

        var probe = new DotaUtilityProbe(
            memory,
            new FixedAddressResolver(addresses),
            offsets);

        var undewardedSnapshot = await probe.ProbeAsync(CancellationToken.None);
        Assert.True(undewardedSnapshot.IsInEnemySentry);
        Assert.Equal(VisibilityState.Visible, undewardedSnapshot.State);

        // Now remove modifier_truesight and invisibility, and place a dormant enemy Observer Ward (inBm = False, flags = 0x1080)
        // at (1100, 0, 0) and a dormant enemy Sentry Ward (inBm = False, 0 modifiers) at (800, 0, 0).
        memory.Write(manager + 0x10, 0);
        memory.Write(hero + (ulong)offsets.BaseNpcInvisibilityLevel, 0f);
        memory.Write(hero + (ulong)offsets.BaseNpcUnitState64, 0UL);

        const int obsWardIndex = 20;
        const ulong obsWardEntity = 0x9100;
        const ulong obsWardSceneNode = 0x9200;
        const ulong obsWardNamePtr = 0x9300;
        var obsIdentity = chunk + (ulong)(obsWardIndex * offsets.EntityListEntryStride);
        memory.Write(obsIdentity, obsWardEntity);
        memory.Write(obsIdentity + 0x18, obsWardNamePtr);
        memory.Write(obsIdentity + 0x30, 0x1080u); // Dormant in Fog of War, NOT in DataNonSpectatorNpcVisibleState bitmap
        memory.Write(obsIdentity + (ulong)offsets.EntityIdentityHandle, 0x0001_8014u);
        WriteNullTerminatedAscii(memory, obsWardNamePtr, "npc_dota_ward_base", 96);
        memory.Write(obsWardEntity + (ulong)offsets.EntityInstanceIdentity, obsIdentity);
        memory.Write(obsWardEntity + (ulong)offsets.BaseEntityTeamNumber, (byte)3);
        memory.Write(obsWardEntity + (ulong)offsets.BaseEntityLifeState, (byte)0);
        memory.Write(obsWardEntity + (ulong)offsets.BaseEntityGameSceneNode, obsWardSceneNode);
        memory.Write(obsWardSceneNode + (ulong)offsets.GameSceneNodeAbsOrigin, new Vector3(1100f, 0f, 0f));

        const int senWardIndex = 22;
        const ulong senWardEntity = 0x9400;
        const ulong senWardSceneNode = 0x9500;
        const ulong senWardNamePtr = 0x9600;
        var senIdentity = chunk + (ulong)(senWardIndex * offsets.EntityListEntryStride);
        memory.Write(senIdentity, senWardEntity);
        memory.Write(senIdentity + 0x18, senWardNamePtr);
        memory.Write(senIdentity + 0x30, 0x1080u); // Dormant in Fog of War
        memory.Write(senIdentity + (ulong)offsets.EntityIdentityHandle, 0x0001_8016u);
        WriteNullTerminatedAscii(memory, senWardNamePtr, "npc_dota_ward_base_truesight", 96);
        memory.Write(senWardEntity + (ulong)offsets.EntityInstanceIdentity, senIdentity);
        memory.Write(senWardEntity + (ulong)offsets.BaseEntityTeamNumber, (byte)3);
        memory.Write(senWardEntity + (ulong)offsets.BaseEntityLifeState, (byte)0);
        memory.Write(senWardEntity + (ulong)offsets.BaseEntityGameSceneNode, senWardSceneNode);
        memory.Write(senWardSceneNode + (ulong)offsets.GameSceneNodeAbsOrigin, new Vector3(800f, 0f, 0f));

        var dormantWardSnapshot = await probe.ProbeAsync(CancellationToken.None);
        Assert.Equal(VisibilityState.Visible, dormantWardSnapshot.State);
        Assert.True(dormantWardSnapshot.IsInEnemySentry);
        Assert.NotNull(dormantWardSnapshot.EnemyWards);
        Assert.Equal(2, dormantWardSnapshot.EnemyWards.Count);
    }

    private static void WriteNullTerminatedAscii(FakeProcessMemoryAccessor memory, ulong address, string text, int bufferLength)
    {
        var bytes = new byte[bufferLength];
        System.Text.Encoding.ASCII.GetBytes(text, bytes);
        memory.WriteBytes(address, bytes);
    }

    private static DotaResolvedAddresses SeedScenario(
        FakeProcessMemoryAccessor memory,
        DotaOffsets offsets,
        bool enemyCanSeeHero,
        int legacyVisibilityMask)
    {
        const ulong entitySystemGlobal = 0x1000;
        const ulong networkClientGlobal = 0x1100;
        const ulong teamDataHandleArray = 0x1200;
        const ulong entitySystem = 0x2000;
        const ulong networkClient = 0x3000;
        const ulong chunk = 0x4000;
        const ulong controller = 0x5000;
        const ulong hero = 0x6000;
        const ulong sceneNode = 0x6800;
        const ulong enemyTeamData = 0x7000;
        const int controllerIndex = 12;
        const int heroIndex = 33;
        const int enemyTeamDataIndex = 55;
        const uint heroHandle = 0x0001_8021;
        const uint enemyTeamDataHandle = 0x0001_8037;

        memory.TryAttach(1337);
        memory.Write(entitySystemGlobal, entitySystem);
        memory.Write(networkClientGlobal, networkClient);
        memory.Write(
            networkClient + (ulong)offsets.NetworkGameClientLocalPlayer,
            controllerIndex - 1);

        memory.Write(
            entitySystem + (ulong)offsets.EntityListFirstChunkOffset,
            chunk);
        memory.Write(
            chunk + (ulong)(controllerIndex * offsets.EntityListEntryStride),
            controller);
        memory.Write(0x1300UL, controller);
        var controllerIdentity = chunk + (ulong)(controllerIndex * offsets.EntityListEntryStride);
        memory.Write(controllerIdentity + (ulong)offsets.EntityIdentityHandle, 0x1800Cu);
        memory.Write(controller + (ulong)offsets.EntityInstanceIdentity, controllerIdentity);
        memory.Write(controller + (ulong)offsets.PlayerControllerIsLocalPlayer, (byte)1);
        memory.Write(controller + (ulong)offsets.PlayerControllerIsHltv, (byte)0);
        memory.Write(controller + (ulong)offsets.BaseEntityTeamNumber, (byte)2);
        memory.Write(
            controller + (ulong)offsets.PlayerControllerPlayerId,
            5);
        memory.Write(
            controller + (ulong)offsets.PlayerControllerAssignedHero,
            heroHandle);
        memory.Write(
            chunk + (ulong)(heroIndex * offsets.EntityListEntryStride),
            hero);
        memory.Write(chunk + (ulong)(heroIndex * offsets.EntityListEntryStride) + (ulong)offsets.EntityIdentityHandle, heroHandle);
        memory.Write(
            chunk + (ulong)(enemyTeamDataIndex * offsets.EntityListEntryStride),
            enemyTeamData);
        memory.Write(chunk + (ulong)(enemyTeamDataIndex * offsets.EntityListEntryStride) + (ulong)offsets.EntityIdentityHandle, enemyTeamDataHandle);

        memory.Write(
            hero + (ulong)offsets.BaseEntityTeamNumber,
            (byte)2);
        memory.Write(
            hero + (ulong)offsets.BaseEntityGameSceneNode,
            sceneNode);
        memory.Write(
            sceneNode + (ulong)offsets.GameSceneNodeAbsOrigin,
            Vector3.Zero);
        memory.Write(
            hero + (ulong)offsets.BaseModelEntityTeamVisibilityBitmask,
            legacyVisibilityMask);

        memory.Write(
            teamDataHandleArray + (3UL * sizeof(uint)),
            enemyTeamDataHandle);
        memory.Write(
            enemyTeamData + (ulong)offsets.BaseEntityTeamNumber,
            (byte)3);

        var heroWordIndex = heroIndex / 64;
        var heroBit = 1UL << (heroIndex % 64);
        memory.Write(
            enemyTeamData
            + (ulong)offsets.DataNonSpectatorNpcVisibleState
            + (ulong)(heroWordIndex * sizeof(ulong)),
            enemyCanSeeHero ? heroBit : 0UL);

        return new DotaResolvedAddresses(
            entitySystemGlobal,
            networkClientGlobal,
            teamDataHandleArray,
            0x1300);
    }

    private sealed class FixedAddressResolver(
        DotaResolvedAddresses addresses) : IDotaAddressResolver
    {
        public bool TryResolve(
            out DotaResolvedAddresses resolvedAddresses,
            out string detail)
        {
            resolvedAddresses = addresses;
            detail = "Resolved test addresses.";
            return true;
        }
    }
}
