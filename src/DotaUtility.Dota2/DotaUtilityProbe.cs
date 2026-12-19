using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using DotaUtility.Application;
using DotaUtility.Domain;
using DotaUtility.Memory;

namespace DotaUtility.Dota2;

public sealed class DotaUtilityProbe : IVisibilityProbe
{
    private const string DotaProcessName = "dota2";
    private const string ServerModuleName = "server.dll";

    private static readonly BytePattern ServerEntitySystemPattern =
        BytePattern.Parse("48 89 0D ?? ?? ?? ?? E9 ?? ?? ?? ?? CC");

    private static readonly BytePattern ServerEntitySystemFallbackPattern =
        BytePattern.Parse("48 8B 1D ?? ?? ?? ?? 48 89 1D ?? ?? ?? ?? 4C 63 B3");

    private static readonly BytePattern ClientFogOfWarSystemPattern =
        BytePattern.Parse("41 8B D4 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 8B D8 48 85 C0 0F 84");

    private static readonly BytePattern ClientParticleManagerPattern =
        BytePattern.Parse("4C 8B 0D ?? ?? ?? ?? 49 63 81 98 00 00 00 85 C0");

    private readonly IProcessMemoryAccessor _memory;
    private readonly IDotaAddressResolver _addressResolver;
    private readonly DotaOffsets _offsets;
    private readonly LocalPlayerContextReader _localPlayer;
    private readonly ClientTeamVisibilityReader _teamVisibility;
    private readonly Source2EntityResolver _entities;
    private readonly IDotaBuildCompatibilityGate? _buildCompatibility;
    private readonly object _serverGate = new();
    private readonly Dictionary<int, EnemyHeroMinimapMarker> _lastKnownEnemyHeroes = new();
    private readonly Dictionary<int, Vector3> _dormantHeroSceneOrigins = new();
    private readonly Dictionary<int, DateTimeOffset> _lastHeroLiveUpdateUtc = new();
    private readonly Dictionary<ulong, Vector2> _lastObservedParticleOrigins = new();
    private readonly Dictionary<ulong, ActiveTeleportEntry> _activeEnemyTeleports = new();
    private readonly Dictionary<int, CachedWardEntry> _lastKnownEnemyWards = new();
    private bool _hasInitializedParticleBaseline;
    private ulong _lastKnownHeroContextEntitySystem;
    private ServerCacheKey? _serverCacheKey;
    private ulong _cachedServerEntitySystemGlobal;
    private ClientFogCacheKey? _clientFogCacheKey;
    private ulong _cachedClientFogSystemAddress;
    private ClientFogCacheKey? _clientParticleCacheKey;
    private ulong _cachedClientParticleManagerGlobal;

    public DotaUtilityProbe(
        IProcessMemoryAccessor memory,
        IDotaAddressResolver addressResolver,
        DotaOffsets offsets,
        IDotaBuildCompatibilityGate? buildCompatibility = null)
    {
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _addressResolver = addressResolver ?? throw new ArgumentNullException(nameof(addressResolver));
        _offsets = offsets ?? throw new ArgumentNullException(nameof(offsets));
        _buildCompatibility = buildCompatibility;
        _localPlayer = new LocalPlayerContextReader(memory, offsets);
        _teamVisibility = new ClientTeamVisibilityReader(memory, offsets);
        _entities = new Source2EntityResolver(memory, offsets);
    }

    public Task<VisibilitySnapshot> ProbeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_memory.IsAttached && !_memory.TryAttach(DotaProcessName))
        {
            return Task.FromResult(VisibilitySnapshot.Unknown(
                "dota2.exe is not running or cannot be opened with read/query access."));
        }

        var processId = _memory.ProcessId;
        var attachmentGeneration = (_memory as IProcessAttachmentGeneration)?.AttachmentGeneration;
        if (AttachmentChanged(processId, attachmentGeneration))
        {
            return Task.FromResult(AttachmentChangedUnknown());
        }

        if (_buildCompatibility is not null
            && !_buildCompatibility.TryValidate(out var compatibilityDetail))
        {
            return Task.FromResult(AttachedUnknown(processId, compatibilityDetail));
        }

        if (AttachmentChanged(processId, attachmentGeneration))
        {
            return Task.FromResult(AttachmentChangedUnknown());
        }

        if (!_addressResolver.TryResolve(out var addresses, out var resolverDetail))
        {
            return Task.FromResult(AttachedUnknown(processId, resolverDetail));
        }

        if (AttachmentChanged(processId, attachmentGeneration))
        {
            return Task.FromResult(AttachmentChangedUnknown());
        }

        if (!TryReadPointer(addresses.EntitySystemGlobalAddress, out var entitySystem))
        {
            return Task.FromResult(AttachedUnknown(processId,
                "Entity-system global resolved, but its pointer could not be read. Dota may be loading or the signature may need an update."));
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!_localPlayer.TryRead(entitySystem, addresses.LocalControllerArrayAddress, out var local, out var localDetail))
        {
            return Task.FromResult(AttachedUnknown(processId, localDetail));
        }

        var enemyTeam = local.LocalTeam == 2 ? 3 : 2;
        int? legacyMask = null;
        if (_memory.TryRead<int>(local.HeroAddress + (ulong)_offsets.BaseModelEntityTeamVisibilityBitmask, out var rawMask))
        {
            legacyMask = rawMask;
        }

        var hasVisibility = _teamVisibility.TryReadEnemyVisibility(
            addresses.TeamDataHandleArrayAddress,
            entitySystem,
            enemyTeam,
            local.HeroEntityIndex,
            out var sample,
            out var visibilityDetail);
        var isVisible = sample.IsVisible;

        if (!hasVisibility
            && TryReadLocalServerHeroVisibility(
                processId,
                attachmentGeneration,
                local,
                enemyTeam,
                out var serverVisible,
                out var serverMask,
                out var serverDetail))
        {
            hasVisibility = true;
            isVisible = serverVisible;
            legacyMask = serverMask;
            visibilityDetail = serverDetail;
        }

        var usedClientOnlineVisibility = false;
        var isHeroEligibleForWardVision = false;
        if (!hasVisibility
            && TryReadClientOnlineHeroVisibility(
                processId,
                attachmentGeneration,
                addresses.TeamDataHandleArrayAddress,
                entitySystem,
                local,
                enemyTeam,
                out var clientOnlineVisible,
                out var clientOnlineDetail,
                out isHeroEligibleForWardVision))
        {
            hasVisibility = true;
            usedClientOnlineVisibility = true;
            isVisible = clientOnlineVisible;
            visibilityDetail = clientOnlineDetail;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!TryReadPointer(addresses.EntitySystemGlobalAddress, out var currentEntitySystem)
            || currentEntitySystem != entitySystem
            || !_localPlayer.TryRead(currentEntitySystem, addresses.LocalControllerArrayAddress, out var currentLocal, out _)
            || currentLocal != local)
        {
            return Task.FromResult(AttachedUnknown(processId,
                "Match or local controller/hero identity changed during the visibility sample; waiting for a fresh context."));
        }

        // A process can detach/re-attach with identical PID, module layout and
        // controller data. Identity rereads alone cannot detect that transition.
        if (AttachmentChanged(processId, attachmentGeneration))
        {
            return Task.FromResult(AttachmentChangedUnknown());
        }

        var (enemyHeroes, enemyTeleports, enemyWards) = ReadEnemyHeroMinimapMarkersAndTeleports(
            processId,
            attachmentGeneration,
            entitySystem,
            local,
            enemyTeam);
        var isInEnemySentry = IsLocalHeroInEnemySentryRange(
            addresses.TeamDataHandleArrayAddress,
            entitySystem,
            local,
            enemyTeam,
            enemyWards);
        if (usedClientOnlineVisibility
            && !isVisible
            && isHeroEligibleForWardVision
            && TryCheckEnemyObserverWardVisibility(
                processId,
                attachmentGeneration,
                local,
                enemyWards,
                out var wardVisDetail))
        {
            isVisible = true;
            visibilityDetail = wardVisDetail;
        }

        // Unavailable opposing-team data is not replaced with own-team data,
        // legacy hero masks, terrain FoW, or any other unvalidated heuristic.
        var state = hasVisibility
            ? isVisible ? VisibilityState.Visible : VisibilityState.Hidden
            : VisibilityState.Unknown;
        return Task.FromResult(new VisibilitySnapshot(
            state,
            DateTimeOffset.UtcNow,
            IsAttached: true,
            ProcessId: processId,
            LocalTeam: local.LocalTeam,
            EnemyTeam: enemyTeam,
            RawVisibilityMask: legacyMask,
            Detail: $"{visibilityDetail} Local Dota PlayerID {local.DotaPlayerId}; controller entity #{local.ControllerEntityIndex}.",
            HeroAddress: local.HeroAddress,
            LocalPlayerId: local.DotaPlayerId,
            IsInEnemySentry: isInEnemySentry,
            EnemyHeroes: enemyHeroes,
            EnemyTeleports: enemyTeleports,
            EnemyWards: enemyWards));
    }

    private (
        IReadOnlyList<EnemyHeroMinimapMarker> Heroes,
        IReadOnlyList<EnemyHeroTeleportMarker> Teleports,
        IReadOnlyList<EnemyWardMarker> Wards) ReadEnemyHeroMinimapMarkersAndTeleports(
        int? processId,
        long? attachmentGeneration,
        ulong entitySystem,
        LocalPlayerContext local,
        int enemyTeam)
    {
        if (entitySystem != _lastKnownHeroContextEntitySystem)
        {
            _lastKnownEnemyHeroes.Clear();
            _dormantHeroSceneOrigins.Clear();
            _lastHeroLiveUpdateUtc.Clear();
            _lastObservedParticleOrigins.Clear();
            _activeEnemyTeleports.Clear();
            _lastKnownEnemyWards.Clear();
            _hasInitializedParticleBaseline = false;
            _lastKnownHeroContextEntitySystem = entitySystem;
        }

        var now = DateTimeOffset.UtcNow;
        var liveMarkers = new Dictionary<int, EnemyHeroMinimapMarker>();
        var liveWards = new Dictionary<int, EnemyWardMarker>();
        var hasServerAuthoritativeState = false;

        // 1. If local server.dll is active (Local Lobby / Hero Demo / Arcade Host), read authoritative server positions across all 32 chunks.
        if (processId is int pid
            && TryResolveServerEntitySystemGlobal(pid, attachmentGeneration, out var serverEntitySystemGlobal)
            && TryReadPointer(serverEntitySystemGlobal, out var serverEntitySystem)
            && IsUserPointer(serverEntitySystem))
        {
            hasServerAuthoritativeState = true;
            foreach (var entry in EnumerateEntityIdentities(serverEntitySystem))
            {
                if (entry.EntityIndex <= 0 || entry.EntityIndex == local.HeroEntityIndex)
                {
                    continue;
                }

                var serverEntity = entry.EntityAddress;
                if (!_memory.TryRead<byte>(serverEntity + (ulong)_offsets.ServerBaseEntityTeamNumber, out var serverTeam)
                    || serverTeam != enemyTeam)
                {
                    continue;
                }

                if (TryReadWardType(serverEntity, out var isServerSentry))
                {
                    Vector3 wardServerOrigin = default;
                    var hasWardServerOrigin = TryReadPointer(serverEntity + 0x30, out var wardBody)
                        && TryReadPointer(wardBody + 0x08, out var wardServerSceneNode)
                        && _memory.TryRead(wardServerSceneNode + 0xC8, out wardServerOrigin)
                        && IsValidWorldOrigin(wardServerOrigin);

                    if (!_memory.TryRead<byte>(serverEntity + 0x2D8, out var serverWardLife)
                        || serverWardLife != 0)
                    {
                        _lastKnownEnemyWards.Remove(entry.EntityIndex);
                        if (hasWardServerOrigin)
                        {
                            RemoveNearbyCachedWards(wardServerOrigin, liveWards);
                        }

                        continue;
                    }

                    if (hasWardServerOrigin)
                    {
                        RemoveNearbyParticleCachedWards(wardServerOrigin, liveWards);
                        var wardMarker = new EnemyWardMarker(
                            entry.EntityIndex,
                            isServerSentry,
                            wardServerOrigin.X,
                            wardServerOrigin.Y,
                            wardServerOrigin.Z,
                            Radius: isServerSentry ? 1050f : 1600f);
                        liveWards[entry.EntityIndex] = wardMarker;
                        _lastKnownEnemyWards[entry.EntityIndex] = new CachedWardEntry(wardMarker, now, now);
                    }

                    continue;
                }

                if (!TryReadHeroShortName(serverEntity, out var heroName))
                {
                    continue;
                }

                if (!_memory.TryRead<byte>(serverEntity + 0x2D8, out var serverLifeState)
                    || serverLifeState != 0)
                {
                    _lastKnownEnemyHeroes.Remove(entry.EntityIndex);
                    _dormantHeroSceneOrigins.Remove(entry.EntityIndex);
                    _lastHeroLiveUpdateUtc.Remove(entry.EntityIndex);
                    continue;
                }

                if (TryReadPointer(serverEntity + 0x30, out var bodyComponent)
                    && TryReadPointer(bodyComponent + 0x08, out var serverSceneNode)
                    && _memory.TryRead<Vector3>(serverSceneNode + 0xC8, out var serverOrigin)
                    && IsValidWorldOrigin(serverOrigin))
                {
                    var isVisibleToLocalTeam = _memory.TryRead<int>(serverEntity + (ulong)_offsets.ServerBaseModelEntityTeamVisibilityBitmask, out var serverVisMask)
                        && (serverVisMask & (1 << local.LocalTeam)) != 0;
                    var marker = new EnemyHeroMinimapMarker(
                        entry.EntityIndex,
                        heroName,
                        serverOrigin.X,
                        serverOrigin.Y,
                        IsLive: true,
                        WorldZ: serverOrigin.Z,
                        IsVisibleToLocalTeam: isVisibleToLocalTeam);
                    liveMarkers[entry.EntityIndex] = marker;
                    _lastKnownEnemyHeroes[entry.EntityIndex] = marker;
                    _lastHeroLiveUpdateUtc[entry.EntityIndex] = now;
                }
            }
        }

        // 2. Read enemy and allied heroes from client.dll across player controllers and all 32 entity chunks.
        var enemyHeroDescriptors = new Dictionary<int, ClientEnemyHeroDescriptor>();
        var shortNameToEnemyHeroIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var handleToHeroIndex = new Dictionary<uint, int>();
        var indexToHeroIndex = new Dictionary<int, int>();
        var alliedHandles = new HashSet<uint>();
        var alliedIndices = new HashSet<int>();
        var alliedHeroPositions = new List<(string ShortName, Vector3 Origin)>();
        var alliedWardPositions = new List<Vector3>();
        var ownedEntities = new List<(EntityIdentityEntry Entry, uint OwnerHandle)>();

        var maxControllers = Math.Clamp(_offsets.MaxPlayerControllerEntityIndex, 1, 64);
        for (var ctrlIndex = 1; ctrlIndex <= maxControllers; ctrlIndex++)
        {
            var controller = _entities.ResolveByIndex(entitySystem, ctrlIndex);
            if (!IsUserPointer(controller)
                || !_memory.TryRead<byte>(controller + (ulong)_offsets.BaseEntityTeamNumber, out var ctrlTeam)
                || !_memory.TryRead<uint>(controller + (ulong)_offsets.PlayerControllerAssignedHero, out var assignedHandle)
                || assignedHandle is 0 or uint.MaxValue or 0xFFFF_FFFEu)
            {
                continue;
            }

            var heroIndex = (int)(assignedHandle & (uint)_offsets.EntityHandleIndexMask);
            if (ctrlTeam == local.LocalTeam)
            {
                alliedHandles.Add(assignedHandle);
                if (heroIndex > 0)
                {
                    alliedIndices.Add(heroIndex);
                }

                continue;
            }

            if (ctrlTeam != enemyTeam || heroIndex <= 0 || heroIndex == local.HeroEntityIndex)
            {
                continue;
            }

            handleToHeroIndex[assignedHandle] = heroIndex;
            indexToHeroIndex[heroIndex] = heroIndex;

            if (TryReadPointer(controller + (ulong)_offsets.EntityInstanceIdentity, out var ctrlIdentity)
                && _memory.TryRead<uint>(ctrlIdentity + (ulong)_offsets.EntityIdentityHandle, out var ctrlHandle)
                && !IsUnattachedParticleHandle(ctrlHandle))
            {
                handleToHeroIndex[ctrlHandle] = heroIndex;
                indexToHeroIndex[ctrlIndex] = heroIndex;
            }

            var heroEntity = _entities.ResolveByHandle(entitySystem, assignedHandle);
            if (!IsUserPointer(heroEntity))
            {
                continue;
            }

            uint identityFlags = 0;
            if (TryReadPointer(heroEntity + (ulong)_offsets.EntityInstanceIdentity, out var heroIdentity))
            {
                _memory.TryRead(heroIdentity + 0x30, out identityFlags);
            }

            ProcessClientEnemyHeroEntity(
                heroIndex,
                heroEntity,
                assignedHandle,
                identityFlags,
                fallbackName: $"H{ctrlIndex}",
                now,
                liveMarkers,
                enemyHeroDescriptors,
                shortNameToEnemyHeroIndex,
                handleToHeroIndex,
                indexToHeroIndex);
        }

        foreach (var entry in EnumerateEntityIdentities(entitySystem))
        {
            if (entry.EntityIndex <= 0)
            {
                continue;
            }

            if (_memory.TryRead<uint>(entry.EntityAddress + 0x514, out var ownerHandle)
                && !IsUnattachedParticleHandle(ownerHandle))
            {
                ownedEntities.Add((entry, ownerHandle));
            }

            if (!_memory.TryRead<byte>(entry.EntityAddress + (ulong)_offsets.BaseEntityTeamNumber, out var entityTeam))
            {
                continue;
            }

            if (entityTeam == local.LocalTeam)
            {
                if (entry.EntityIndex > 64 || entry.EntityIndex == local.HeroEntityIndex)
                {
                    alliedIndices.Add(entry.EntityIndex);
                    if (!IsUnattachedParticleHandle(entry.Handle))
                    {
                        alliedHandles.Add(entry.Handle);
                    }
                }

                if (TryReadWardType(entry.EntityAddress, out _)
                    && TryReadPointer(entry.EntityAddress + (ulong)_offsets.BaseEntityGameSceneNode, out var allyWardSceneNode)
                    && _memory.TryRead<Vector3>(allyWardSceneNode + (ulong)_offsets.GameSceneNodeAbsOrigin, out var allyWardOrigin)
                    && IsValidWorldOrigin(allyWardOrigin))
                {
                    alliedWardPositions.Add(allyWardOrigin);
                    continue;
                }

                if (TryReadHeroShortName(entry.EntityAddress, out var allyHeroName)
                    && TryReadPointer(entry.EntityAddress + (ulong)_offsets.BaseEntityGameSceneNode, out var allySceneNode)
                    && _memory.TryRead<Vector3>(allySceneNode + (ulong)_offsets.GameSceneNodeAbsOrigin, out var allyOrigin)
                    && IsValidWorldOrigin(allyOrigin))
                {
                    alliedHeroPositions.Add((StripHeroPrefix(allyHeroName), allyOrigin));
                }

                continue;
            }

            if (entityTeam == enemyTeam && TryReadWardType(entry.EntityAddress, out var isClientSentry))
            {
                Vector3 clientWardOrigin = default;
                var hasClientWardOrigin = TryReadPointer(entry.EntityAddress + (ulong)_offsets.BaseEntityGameSceneNode, out var clientWardSceneNode)
                    && _memory.TryRead(clientWardSceneNode + (ulong)_offsets.GameSceneNodeAbsOrigin, out clientWardOrigin)
                    && IsValidWorldOrigin(clientWardOrigin);

                if (!_memory.TryRead<byte>(entry.EntityAddress + (ulong)_offsets.BaseEntityLifeState, out var clientWardLife)
                    || clientWardLife != 0)
                {
                    _lastKnownEnemyWards.Remove(entry.EntityIndex);
                    liveWards.Remove(entry.EntityIndex);
                    if (hasClientWardOrigin)
                    {
                        RemoveNearbyCachedWards(clientWardOrigin, liveWards);
                    }

                    continue;
                }

                if (hasClientWardOrigin)
                {
                    RemoveNearbyParticleCachedWards(clientWardOrigin, liveWards);
                    var wardMarker = new EnemyWardMarker(
                        entry.EntityIndex,
                        isClientSentry,
                        clientWardOrigin.X,
                        clientWardOrigin.Y,
                        clientWardOrigin.Z,
                        Radius: isClientSentry ? 1050f : 1600f);
                    liveWards[entry.EntityIndex] = wardMarker;
                    if (_lastKnownEnemyWards.TryGetValue(entry.EntityIndex, out var existingWard))
                    {
                        _lastKnownEnemyWards[entry.EntityIndex] = existingWard with { Marker = wardMarker, LastSeenUtc = now };
                    }
                    else
                    {
                        _lastKnownEnemyWards[entry.EntityIndex] = new CachedWardEntry(wardMarker, now, now);
                    }
                }

                continue;
            }

            if (entry.EntityIndex == local.HeroEntityIndex
                || enemyHeroDescriptors.ContainsKey(entry.EntityIndex)
                || entityTeam != enemyTeam
                || !TryReadHeroShortName(entry.EntityAddress, out var parsedHeroName))
            {
                continue;
            }

            ProcessClientEnemyHeroEntity(
                entry.EntityIndex,
                entry.EntityAddress,
                entry.Handle,
                entry.Flags,
                fallbackName: parsedHeroName,
                now,
                liveMarkers,
                enemyHeroDescriptors,
                shortNameToEnemyHeroIndex,
                handleToHeroIndex,
                indexToHeroIndex);
        }

        // 3. Track Fog-of-War (dormant) enemy hero coordinates and enemy teleports via owned entities, CParticleProperty, and CDOTA_ParticleManager.
        var activeTeleportNpesInSample = new HashSet<ulong>();
        foreach (var (ownedEntry, ownerHandle) in ownedEntities)
        {
            var ownerIdx = (int)(ownerHandle & (uint)_offsets.EntityHandleIndexMask);
            if (alliedHandles.Contains(ownerHandle) || (ownerIdx > 0 && alliedIndices.Contains(ownerIdx)))
            {
                alliedIndices.Add(ownedEntry.EntityIndex);
                if (ownedEntry.Handle is not (0 or uint.MaxValue or 0xFFFF_FFFEu))
                {
                    alliedHandles.Add(ownedEntry.Handle);
                }

                continue;
            }

            if (!TryResolveOwnerHeroIndex(ownerHandle, handleToHeroIndex, indexToHeroIndex, out var ownerHeroIndex)
                || !enemyHeroDescriptors.TryGetValue(ownerHeroIndex, out var ownerDescriptor))
            {
                continue;
            }

            if (ownedEntry.Handle is not (0 or uint.MaxValue or 0xFFFF_FFFEu))
            {
                handleToHeroIndex.TryAdd(ownedEntry.Handle, ownerHeroIndex);
            }

            indexToHeroIndex.TryAdd(ownedEntry.EntityIndex, ownerHeroIndex);

            if ((ownedEntry.Flags & 0x80u) == 0
                && !liveMarkers.ContainsKey(ownerHeroIndex)
                && TryReadPointer(ownedEntry.EntityAddress + (ulong)_offsets.BaseEntityGameSceneNode, out var ownedSceneNode)
                && _memory.TryRead<Vector3>(ownedSceneNode + (ulong)_offsets.GameSceneNodeAbsOrigin, out var ownedOrigin)
                && IsMeaningfulWorldPoint(ownedOrigin))
            {
                ObserveEnemyHeroPositionCandidate(
                    ownedEntry.EntityAddress,
                    ownerDescriptor,
                    ownedOrigin,
                    now,
                    liveMarkers);
            }

            InspectEntityParticleProperty(ownedEntry.EntityAddress, ownerDescriptor, now, liveMarkers, activeTeleportNpesInSample);
        }

        foreach (var descriptor in enemyHeroDescriptors.Values)
        {
            InspectEntityParticleProperty(descriptor.HeroAddress, descriptor, now, liveMarkers, activeTeleportNpesInSample);
        }

        if (processId is int clientPid
            && TryResolveClientParticleManagerGlobal(clientPid, attachmentGeneration, out var particleManagerGlobal)
            && TryReadPointer(particleManagerGlobal, out var particleManager)
            && IsUserPointer(particleManager)
            && _memory.TryRead<int>(particleManager + 0x98, out var particleCount)
            && _memory.TryRead<ulong>(particleManager + 0xA0, out var particleListPtr)
            && particleCount is > 0 and <= 16384
            && IsUserPointer(particleListPtr)
            && _memory.TryReadBytes(particleListPtr, particleCount * sizeof(ulong), out var listBytes)
            && listBytes.Length == particleCount * sizeof(ulong))
        {
            var alliedTeleportIndices = new HashSet<int>();
            var teleportHeroByListIndex = new Dictionary<int, (int HeroIndex, string HeroName)>();

            for (var i = 0; i < particleCount; i++)
            {
                var entryPtr = BinaryPrimitives.ReadUInt64LittleEndian(listBytes.AsSpan(i * sizeof(ulong), sizeof(ulong)));
                if (!IsUserPointer(entryPtr) || !TryReadPointer(entryPtr + 0x10, out var npe))
                {
                    continue;
                }

                _memory.TryRead<uint>(npe + 0x50, out var particleEntityHandle);
                _memory.TryRead<ulong>(npe + 0x20, out var collectionPtr);
                var vpcfPath = IsUserPointer(collectionPtr) ? TryReadParticleVpcfPath(collectionPtr) : string.Empty;

                if (vpcfPath.Length > 0
                    && (vpcfPath.Contains("status_effect", StringComparison.OrdinalIgnoreCase)
                        || vpcfPath.Contains("/ui_", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var isTpStart = vpcfPath.Contains("teleport_start", StringComparison.OrdinalIgnoreCase);
                var isTpOrigin = !isTpStart && vpcfPath.Contains("teleport_origin", StringComparison.OrdinalIgnoreCase);
                var isTpEnd = !isTpStart && !isTpOrigin && vpcfPath.Contains("teleport_end", StringComparison.OrdinalIgnoreCase);
                if (isTpStart || isTpOrigin || isTpEnd)
                {
                    if (TryReadTeleportParticleWorldOrigins(npe, collectionPtr, isTpEnd, out var tpOrigin, out var secondarySourceOrigin))
                    {
                        var hasEntityHandle = !IsUnattachedParticleHandle(particleEntityHandle);
                        var handleIndex = hasEntityHandle
                            ? (int)(particleEntityHandle & (uint)_offsets.EntityHandleIndexMask)
                            : 0;
                        var isAlliedHandle = hasEntityHandle
                            && (alliedHandles.Contains(particleEntityHandle)
                                || (handleIndex > 0 && alliedIndices.Contains(handleIndex)));

                        var tpHeroIndex = 0;
                        var tpHeroName = string.Empty;

                        if (hasEntityHandle && !isAlliedHandle)
                        {
                            if (TryResolveOwnerHeroIndex(particleEntityHandle, handleToHeroIndex, indexToHeroIndex, out var resolvedTpHero)
                                && enemyHeroDescriptors.TryGetValue(resolvedTpHero, out var tpDesc))
                            {
                                tpHeroIndex = resolvedTpHero;
                                tpHeroName = tpDesc.HeroName;
                            }
                            else if (handleIndex > 0)
                            {
                                var entAddr = _entities.ResolveByIndex(entitySystem, handleIndex);
                                if (IsUserPointer(entAddr)
                                    && _memory.TryRead<byte>(entAddr + (ulong)_offsets.BaseEntityTeamNumber, out var entTeam))
                                {
                                    if (entTeam == local.LocalTeam)
                                    {
                                        isAlliedHandle = true;
                                    }
                                    else if (entTeam == enemyTeam && TryReadHeroShortName(entAddr, out var directHeroName))
                                    {
                                        tpHeroIndex = handleIndex;
                                        tpHeroName = directHeroName;
                                    }
                                }
                            }
                        }

                        var sourceCheckOrigin = isTpEnd && IsMeaningfulWorldPoint(secondarySourceOrigin)
                            ? secondarySourceOrigin
                            : tpOrigin;
                        var isNearAlliedHero = (!isTpEnd || IsMeaningfulWorldPoint(secondarySourceOrigin))
                            && alliedHeroPositions.Any(ally =>
                                Vector2.DistanceSquared(
                                    new Vector2(ally.Origin.X, ally.Origin.Y),
                                    new Vector2(sourceCheckOrigin.X, sourceCheckOrigin.Y)) <= 220f * 220f);

                        if (isAlliedHandle || isNearAlliedHero || IsNearIndex(i, alliedTeleportIndices, 3))
                        {
                            alliedTeleportIndices.Add(i);
                        }
                        else
                        {
                            if (tpHeroIndex <= 0 || string.IsNullOrWhiteSpace(tpHeroName))
                            {
                                if (TryFindNearbyTeleportHero(i, teleportHeroByListIndex, out var pairedHero))
                                {
                                    tpHeroIndex = pairedHero.HeroIndex;
                                    tpHeroName = pairedHero.HeroName;
                                }
                                else if (!isTpEnd || IsMeaningfulWorldPoint(secondarySourceOrigin))
                                {
                                    foreach (var cachedHero in _lastKnownEnemyHeroes.Values)
                                    {
                                        if (Vector2.DistanceSquared(
                                                new Vector2(cachedHero.WorldX, cachedHero.WorldY),
                                                new Vector2(sourceCheckOrigin.X, sourceCheckOrigin.Y)) <= 700f * 700f)
                                        {
                                            tpHeroIndex = cachedHero.EntityIndex;
                                            tpHeroName = cachedHero.HeroName;
                                            break;
                                        }
                                    }
                                }
                            }

                            if (tpHeroIndex > 0 && !string.IsNullOrWhiteSpace(tpHeroName))
                            {
                                teleportHeroByListIndex[i] = (tpHeroIndex, tpHeroName);
                                if (!isTpEnd && enemyHeroDescriptors.TryGetValue(tpHeroIndex, out var startDesc))
                                {
                                    ObserveEnemyHeroPositionCandidate(npe, startDesc, tpOrigin, now, liveMarkers);
                                }
                                else if (isTpEnd
                                    && IsMeaningfulWorldPoint(secondarySourceOrigin)
                                    && enemyHeroDescriptors.TryGetValue(tpHeroIndex, out var endSourceDesc))
                                {
                                    ObserveEnemyHeroPositionCandidate(npe ^ 0x5555_5555_5555_5555UL, endSourceDesc, secondarySourceOrigin, now, liveMarkers);
                                }
                            }

                            RecordEnemyTeleportParticle(npe, tpHeroIndex, tpHeroName, tpOrigin, isTpEnd, now, activeTeleportNpesInSample);
                            if (isTpEnd && IsMeaningfulWorldPoint(secondarySourceOrigin))
                            {
                                RecordEnemyTeleportParticle(
                                    npe ^ 0x5555_5555_5555_5555UL,
                                    tpHeroIndex,
                                    tpHeroName,
                                    secondarySourceOrigin,
                                    isDestination: false,
                                    now,
                                    activeTeleportNpesInSample);
                            }
                        }
                    }

                    continue;
                }

                if (vpcfPath.Length > 0
                    && IsPlacedWardParticle(vpcfPath, out var isParticleSentry)
                    && TryReadParticleEffectWorldOrigin(npe, vpcfPath, out var wardParticleOrigin))
                {
                    var hasWardHandle = !IsUnattachedParticleHandle(particleEntityHandle);
                    var handleIdx = hasWardHandle
                        ? (int)(particleEntityHandle & (uint)_offsets.EntityHandleIndexMask)
                        : 0;
                    var isAlliedWard = (hasWardHandle
                            && (alliedHandles.Contains(particleEntityHandle) || (handleIdx > 0 && alliedIndices.Contains(handleIdx))))
                        || alliedWardPositions.Any(pos => Vector2.DistanceSquared(new Vector2(pos.X, pos.Y), new Vector2(wardParticleOrigin.X, wardParticleOrigin.Y)) <= 160f * 160f);

                    if (!isAlliedWard)
                    {
                        var alreadyTracked = liveWards.Values.Any(w =>
                            Vector2.DistanceSquared(new Vector2(w.WorldX, w.WorldY), new Vector2(wardParticleOrigin.X, wardParticleOrigin.Y)) <= 160f * 160f);
                        if (!alreadyTracked)
                        {
                            var wardKey = ResolveParticleWardKey(entitySystem, handleIdx, npe, wardParticleOrigin, isParticleSentry);
                            var wardMarker = new EnemyWardMarker(
                                wardKey,
                                isParticleSentry,
                                wardParticleOrigin.X,
                                wardParticleOrigin.Y,
                                wardParticleOrigin.Z,
                                Radius: isParticleSentry ? 1050f : 1600f);
                            liveWards[wardKey] = wardMarker;
                            if (_lastKnownEnemyWards.TryGetValue(wardKey, out var existingParticleWard))
                            {
                                _lastKnownEnemyWards[wardKey] = existingParticleWard with { Marker = wardMarker, LastSeenUtc = now };
                            }
                            else
                            {
                                _lastKnownEnemyWards[wardKey] = new CachedWardEntry(wardMarker, now, now);
                            }
                        }
                    }

                    continue;
                }

                // Match particle to an enemy hero by handle OR by wearable/skill .vpcf path.
                ClientEnemyHeroDescriptor targetDescriptor = default;
                var matched = false;
                if (!IsUnattachedParticleHandle(particleEntityHandle)
                    && TryResolveOwnerHeroIndex(particleEntityHandle, handleToHeroIndex, indexToHeroIndex, out var targetHeroIndex)
                    && enemyHeroDescriptors.TryGetValue(targetHeroIndex, out targetDescriptor))
                {
                    matched = true;
                }
                else if (vpcfPath.Length > 0
                    && !IsVictimOrTargetParticle(vpcfPath)
                    && (IsUnattachedParticleHandle(particleEntityHandle)
                        || (particleEntityHandle & 0x4000_0000u) != 0
                        || (particleEntityHandle & (uint)_offsets.EntityHandleIndexMask) >= 2048)
                    && TryMatchHeroByVpcfPath(vpcfPath, shortNameToEnemyHeroIndex, enemyHeroDescriptors, out var vpcfHeroDesc, out var matchedShortName))
                {
                    if (TryReadParticleEffectWorldOrigin(npe, vpcfPath, out var candidateOrigin))
                    {
                        var nearSameAlly = alliedHeroPositions.Any(ally =>
                            string.Equals(ally.ShortName, matchedShortName, StringComparison.OrdinalIgnoreCase)
                            && Vector2.DistanceSquared(new Vector2(ally.Origin.X, ally.Origin.Y), new Vector2(candidateOrigin.X, candidateOrigin.Y)) <= 260f * 260f);
                        if (!nearSameAlly)
                        {
                            ObserveEnemyHeroPositionCandidate(
                                npe,
                                vpcfHeroDesc,
                                candidateOrigin,
                                now,
                                liveMarkers);
                        }
                    }

                    continue;
                }

                if (matched && TryReadParticleEffectWorldOrigin(npe, vpcfPath, out var particleOrigin))
                {
                    ObserveEnemyHeroPositionCandidate(
                        npe,
                        targetDescriptor,
                        particleOrigin,
                        now,
                        liveMarkers);
                }
            }
        }

        // Expire finished teleports and update hero position to destination when a paired teleport_end completes.
        var activeTeleports = FinalizeActiveEnemyTeleports(now, activeTeleportNpesInSample, enemyHeroDescriptors, liveMarkers);
        _hasInitializedParticleBaseline = true;

        // 4. Merge any cached enemy heroes that are currently in Fog of War so their minimap/screen icon stays visible at their latest tracked coords.
        foreach (var (index, cached) in _lastKnownEnemyHeroes)
        {
            if (!liveMarkers.ContainsKey(index))
            {
                var isRecentlyUpdated = _lastHeroLiveUpdateUtc.TryGetValue(index, out var lastUpdate)
                    && (now - lastUpdate).TotalSeconds <= 2.5;
                liveMarkers[index] = cached with
                {
                    IsLive = isRecentlyUpdated,
                    IsVisibleToLocalTeam = false,
                };
            }
        }

        // 5. Merge cached stationary enemy wards that entered Fog of War while still alive and within their ward lifetime.
        if (!hasServerAuthoritativeState && _lastKnownEnemyWards.Count > 0)
        {
            var expiredWardKeys = new List<int>();
            foreach (var (wardIdx, cachedWard) in _lastKnownEnemyWards)
            {
                var maxLifetimeSeconds = cachedWard.Marker.IsSentry ? 420.0 : 360.0;
                if ((now - cachedWard.FirstSeenUtc).TotalSeconds > maxLifetimeSeconds)
                {
                    expiredWardKeys.Add(wardIdx);
                    continue;
                }

                if (wardIdx > 0)
                {
                    var wardEntity = _entities.ResolveByIndex(entitySystem, wardIdx);
                    if (!IsUserPointer(wardEntity)
                        || !TryReadWardType(wardEntity, out _)
                        || (_memory.TryRead<byte>(wardEntity + (ulong)_offsets.BaseEntityLifeState, out var wardLife) && wardLife != 0))
                    {
                        expiredWardKeys.Add(wardIdx);
                        continue;
                    }
                }
                else if (alliedWardPositions.Any(pos =>
                    Vector2.DistanceSquared(
                        new Vector2(pos.X, pos.Y),
                        new Vector2(cachedWard.Marker.WorldX, cachedWard.Marker.WorldY)) <= 160f * 160f))
                {
                    expiredWardKeys.Add(wardIdx);
                    continue;
                }

                liveWards.TryAdd(wardIdx, cachedWard.Marker);
            }

            foreach (var expiredKey in expiredWardKeys)
            {
                _lastKnownEnemyWards.Remove(expiredKey);
                liveWards.Remove(expiredKey);
            }
        }

        return (
            liveMarkers.Values.OrderBy(static m => m.EntityIndex).ToArray(),
            activeTeleports,
            liveWards.Values.OrderBy(static w => w.EntityIndex).ToArray());
    }

    private int ResolveParticleWardKey(
        ulong entitySystem,
        int handleIdx,
        ulong npe,
        Vector3 wardParticleOrigin,
        bool isParticleSentry)
    {
        if (handleIdx is > 0 and < 16384)
        {
            var resolvedEnt = _entities.ResolveByIndex(entitySystem, handleIdx);
            if (IsUserPointer(resolvedEnt) && TryReadWardType(resolvedEnt, out _))
            {
                return handleIdx;
            }
        }

        var origin2D = new Vector2(wardParticleOrigin.X, wardParticleOrigin.Y);
        foreach (var (existingKey, existingEntry) in _lastKnownEnemyWards)
        {
            if (existingEntry.Marker.IsSentry == isParticleSentry
                && Vector2.DistanceSquared(
                    new Vector2(existingEntry.Marker.WorldX, existingEntry.Marker.WorldY),
                    origin2D) <= 160f * 160f)
            {
                return existingKey;
            }
        }

        return -((int)((npe >> 4) & 0x3FFF_FFFF) + 1);
    }

    private void RemoveNearbyCachedWards(Vector3 wardOrigin, Dictionary<int, EnemyWardMarker> liveWards)
    {
        var origin2D = new Vector2(wardOrigin.X, wardOrigin.Y);
        var keysToRemove = new List<int>();
        foreach (var (key, cached) in _lastKnownEnemyWards)
        {
            if (Vector2.DistanceSquared(new Vector2(cached.Marker.WorldX, cached.Marker.WorldY), origin2D) <= 180f * 180f)
            {
                keysToRemove.Add(key);
            }
        }

        foreach (var key in keysToRemove)
        {
            _lastKnownEnemyWards.Remove(key);
            liveWards.Remove(key);
        }
    }

    private void RemoveNearbyParticleCachedWards(Vector3 wardOrigin, Dictionary<int, EnemyWardMarker> liveWards)
    {
        var origin2D = new Vector2(wardOrigin.X, wardOrigin.Y);
        var keysToRemove = new List<int>();
        foreach (var (key, cached) in _lastKnownEnemyWards)
        {
            if (key < 0 && Vector2.DistanceSquared(new Vector2(cached.Marker.WorldX, cached.Marker.WorldY), origin2D) <= 180f * 180f)
            {
                keysToRemove.Add(key);
            }
        }

        foreach (var key in keysToRemove)
        {
            _lastKnownEnemyWards.Remove(key);
            liveWards.Remove(key);
        }
    }

    private void RecordEnemyTeleportParticle(
        ulong npe,
        int heroIndex,
        string heroName,
        Vector3 origin,
        bool isDestination,
        DateTimeOffset now,
        HashSet<ulong> activeTeleportNpesInSample)
    {
        activeTeleportNpesInSample.Add(npe);
        if (!_activeEnemyTeleports.TryGetValue(npe, out var existing))
        {
            var marker = new EnemyHeroTeleportMarker(
                npe,
                heroName,
                origin.X,
                origin.Y,
                origin.Z,
                isDestination);
            _activeEnemyTeleports[npe] = new ActiveTeleportEntry(
                marker,
                heroIndex,
                FirstSeenUtc: now,
                LastSeenUtc: now);
        }
        else
        {
            var updatedName = !string.IsNullOrWhiteSpace(heroName) ? heroName : existing.Marker.HeroName;
            var updatedHeroIdx = heroIndex > 0 ? heroIndex : existing.HeroIndex;
            _activeEnemyTeleports[npe] = existing with
            {
                HeroIndex = updatedHeroIdx,
                LastSeenUtc = now,
                Marker = existing.Marker with
                {
                    HeroName = updatedName,
                    WorldX = origin.X,
                    WorldY = origin.Y,
                    WorldZ = origin.Z,
                    IsDestination = isDestination,
                },
            };
        }
    }

    private IReadOnlyList<EnemyHeroTeleportMarker> FinalizeActiveEnemyTeleports(
        DateTimeOffset now,
        HashSet<ulong> activeTeleportNpesInSample,
        Dictionary<int, ClientEnemyHeroDescriptor> enemyHeroDescriptors,
        Dictionary<int, EnemyHeroMinimapMarker> liveMarkers)
    {
        if (_activeEnemyTeleports.Count == 0)
        {
            return [];
        }

        var keysToRemove = new List<ulong>();
        foreach (var (key, entry) in _activeEnemyTeleports)
        {
            var ageSeconds = (now - entry.FirstSeenUtc).TotalSeconds;
            var unseenSeconds = (now - entry.LastSeenUtc).TotalSeconds;
            if (!activeTeleportNpesInSample.Contains(key) || unseenSeconds > 0.45 || ageSeconds > 8.0)
            {
                // If an enemy teleport_end lasted >= 2.2s before completing, move the dormant hero marker to the destination!
                if (entry.Marker.IsDestination
                    && ageSeconds >= 2.2
                    && entry.HeroIndex > 0
                    && !liveMarkers.ContainsKey(entry.HeroIndex)
                    && enemyHeroDescriptors.TryGetValue(entry.HeroIndex, out var desc))
                {
                    _lastKnownEnemyHeroes[entry.HeroIndex] = new EnemyHeroMinimapMarker(
                        entry.HeroIndex,
                        desc.HeroName,
                        entry.Marker.WorldX,
                        entry.Marker.WorldY,
                        IsLive: true,
                        WorldZ: entry.Marker.WorldZ,
                        IsVisibleToLocalTeam: false);
                    _lastHeroLiveUpdateUtc[entry.HeroIndex] = now;
                }

                keysToRemove.Add(key);
            }
        }

        foreach (var key in keysToRemove)
        {
            _activeEnemyTeleports.Remove(key);
        }

        // Pair hero names between concurrent start and destination teleports if one resolved a hero name and the other did not.
        string? sharedHeroName = null;
        int sharedHeroIndex = 0;
        foreach (var entry in _activeEnemyTeleports.Values)
        {
            if (!string.IsNullOrWhiteSpace(entry.Marker.HeroName))
            {
                sharedHeroName = entry.Marker.HeroName;
                sharedHeroIndex = entry.HeroIndex;
                break;
            }
        }

        var result = new List<EnemyHeroTeleportMarker>(_activeEnemyTeleports.Count);
        foreach (var (key, entry) in _activeEnemyTeleports.OrderBy(static kv => kv.Key))
        {
            var marker = entry.Marker;
            if (string.IsNullOrWhiteSpace(marker.HeroName) && !string.IsNullOrWhiteSpace(sharedHeroName))
            {
                marker = marker with { HeroName = sharedHeroName };
                _activeEnemyTeleports[key] = entry with { Marker = marker, HeroIndex = sharedHeroIndex };
            }

            // Deduplicate overlapping source markers (e.g. teleport_start + teleport_origin + teleport_end.sortOrigin at the same spot).
            if (!marker.IsDestination
                && result.Any(existing =>
                    !existing.IsDestination
                    && Vector2.DistanceSquared(
                        new Vector2(existing.WorldX, existing.WorldY),
                        new Vector2(marker.WorldX, marker.WorldY)) <= 180f * 180f))
            {
                continue;
            }

            result.Add(marker);
        }

        return result;
    }

    private static bool IsUnattachedParticleHandle(uint handle) =>
        handle is 0 or uint.MaxValue or 0xFFFF_FFFEu or 0x0100_0005u;

    private static bool IsNearIndex(int index, HashSet<int> indices, int maxDistance)
    {
        for (var d = -maxDistance; d <= maxDistance; d++)
        {
            if (indices.Contains(index + d))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryFindNearbyTeleportHero(
        int index,
        Dictionary<int, (int HeroIndex, string HeroName)> map,
        out (int HeroIndex, string HeroName) hero)
    {
        for (var d = -3; d <= 3; d++)
        {
            if (map.TryGetValue(index + d, out hero))
            {
                return true;
            }
        }

        hero = default;
        return false;
    }

    private static bool IsVictimOrTargetParticle(string vpcfPath) =>
        vpcfPath.Contains("_debuff", StringComparison.OrdinalIgnoreCase)
        || vpcfPath.Contains("_buff", StringComparison.OrdinalIgnoreCase)
        || vpcfPath.Contains("_tgt", StringComparison.OrdinalIgnoreCase)
        || vpcfPath.Contains("_impact", StringComparison.OrdinalIgnoreCase)
        || vpcfPath.Contains("_hit", StringComparison.OrdinalIgnoreCase)
        || vpcfPath.Contains("bloodlust", StringComparison.OrdinalIgnoreCase);

    private static bool TryMatchHeroByVpcfPath(
        string vpcfPath,
        Dictionary<string, int> shortNameToHeroIndex,
        Dictionary<int, ClientEnemyHeroDescriptor> descriptors,
        out ClientEnemyHeroDescriptor descriptor,
        out string matchedShortName)
    {
        foreach (var (shortName, heroIndex) in shortNameToHeroIndex)
        {
            if ((vpcfPath.Contains($"/hero_{shortName}/", StringComparison.OrdinalIgnoreCase)
                    || vpcfPath.Contains($"/items/{shortName}/", StringComparison.OrdinalIgnoreCase))
                && descriptors.TryGetValue(heroIndex, out descriptor))
            {
                matchedShortName = shortName;
                return true;
            }
        }

        descriptor = default;
        matchedShortName = string.Empty;
        return false;
    }

    private static string StripHeroPrefix(string heroName)
    {
        const string Prefix = "npc_dota_hero_";
        return heroName.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            ? heroName[Prefix.Length..]
            : heroName;
    }

    private string TryReadParticleVpcfPath(ulong collectionPtr)
    {
        foreach (var offset in new ulong[] { 0x18, 0x10 })
        {
            if (TryReadPointer(collectionPtr + offset, out var p1)
                && TryReadPointer(p1 + 0x08, out var p2)
                && TryReadPointer(p2, out var namePtr)
                && TryReadAsciiIdentifier(namePtr, out var path)
                && (path.StartsWith("particles/", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".vpcf", StringComparison.OrdinalIgnoreCase)))
            {
                return path;
            }
        }

        return string.Empty;
    }

    private void ProcessClientEnemyHeroEntity(
        int heroIndex,
        ulong heroEntity,
        uint heroHandle,
        uint identityFlags,
        string fallbackName,
        DateTimeOffset now,
        Dictionary<int, EnemyHeroMinimapMarker> liveMarkers,
        Dictionary<int, ClientEnemyHeroDescriptor> enemyHeroDescriptors,
        Dictionary<string, int> shortNameToEnemyHeroIndex,
        Dictionary<uint, int> handleToHeroIndex,
        Dictionary<int, int> indexToHeroIndex)
    {
        if (!_memory.TryRead<byte>(heroEntity + (ulong)_offsets.BaseEntityLifeState, out var lifeState))
        {
            return;
        }

        if (lifeState != 0)
        {
            _lastKnownEnemyHeroes.Remove(heroIndex);
            _dormantHeroSceneOrigins.Remove(heroIndex);
            _lastHeroLiveUpdateUtc.Remove(heroIndex);
            liveMarkers.Remove(heroIndex);
            enemyHeroDescriptors.Remove(heroIndex);
            return;
        }

        var heroName = TryReadHeroShortName(heroEntity, out var parsedName)
            ? parsedName
            : fallbackName;
        if (string.IsNullOrWhiteSpace(heroName))
        {
            return;
        }

        var cleanShort = StripHeroPrefix(heroName);
        if (!string.IsNullOrWhiteSpace(cleanShort))
        {
            shortNameToEnemyHeroIndex.TryAdd(cleanShort, heroIndex);
        }

        if (heroHandle is not (0 or uint.MaxValue or 0xFFFF_FFFEu))
        {
            handleToHeroIndex[heroHandle] = heroIndex;
        }

        indexToHeroIndex[heroIndex] = heroIndex;

        var isDormant = (identityFlags & 0x80u) != 0;
        Vector3 sceneOrigin = default;
        var hasSceneOrigin = TryReadPointer(heroEntity + (ulong)_offsets.BaseEntityGameSceneNode, out var sceneNode)
            && _memory.TryRead<Vector3>(sceneNode + (ulong)_offsets.GameSceneNodeAbsOrigin, out sceneOrigin)
            && IsValidWorldOrigin(sceneOrigin);

        var descriptor = new ClientEnemyHeroDescriptor(
            heroIndex,
            heroEntity,
            heroName,
            isDormant,
            hasSceneOrigin,
            sceneOrigin);
        enemyHeroDescriptors[heroIndex] = descriptor;

        // If server.dll already populated liveMarkers[heroIndex], synchronize IsVisibleToLocalTeam with client dormancy state.
        if (liveMarkers.TryGetValue(heroIndex, out var existingServerMarker))
        {
            var updatedMarker = existingServerMarker with { IsVisibleToLocalTeam = !isDormant };
            liveMarkers[heroIndex] = updatedMarker;
            _lastKnownEnemyHeroes[heroIndex] = updatedMarker;
        }

        if (!isDormant && hasSceneOrigin)
        {
            _dormantHeroSceneOrigins.Remove(heroIndex);
            if (!liveMarkers.ContainsKey(heroIndex))
            {
                var marker = new EnemyHeroMinimapMarker(
                    heroIndex,
                    heroName,
                    sceneOrigin.X,
                    sceneOrigin.Y,
                    IsLive: true,
                    WorldZ: sceneOrigin.Z,
                    IsVisibleToLocalTeam: true);
                liveMarkers[heroIndex] = marker;
                _lastKnownEnemyHeroes[heroIndex] = marker;
                _lastHeroLiveUpdateUtc[heroIndex] = now;
            }

            return;
        }

        // Hero is dormant (in Fog of War): do NOT let frozen CGameSceneNode coordinates overwrite newer Fog-of-War updates.
        if (hasSceneOrigin)
        {
            if (_dormantHeroSceneOrigins.TryGetValue(heroIndex, out var prevDormantOrigin))
            {
                var deltaSq = Vector2.DistanceSquared(
                    new Vector2(sceneOrigin.X, sceneOrigin.Y),
                    new Vector2(prevDormantOrigin.X, prevDormantOrigin.Y));
                if (deltaSq > 1f)
                {
                    _dormantHeroSceneOrigins[heroIndex] = sceneOrigin;
                    _lastKnownEnemyHeroes[heroIndex] = new EnemyHeroMinimapMarker(
                        heroIndex,
                        heroName,
                        sceneOrigin.X,
                        sceneOrigin.Y,
                        IsLive: true,
                        WorldZ: sceneOrigin.Z,
                        IsVisibleToLocalTeam: false);
                    _lastHeroLiveUpdateUtc[heroIndex] = now;
                }
            }
            else
            {
                _dormantHeroSceneOrigins[heroIndex] = sceneOrigin;
                if (!_lastKnownEnemyHeroes.ContainsKey(heroIndex))
                {
                    _lastKnownEnemyHeroes[heroIndex] = new EnemyHeroMinimapMarker(
                        heroIndex,
                        heroName,
                        sceneOrigin.X,
                        sceneOrigin.Y,
                        IsLive: false,
                        WorldZ: sceneOrigin.Z,
                        IsVisibleToLocalTeam: false);
                }
            }
        }
    }

    private void InspectEntityParticleProperty(
        ulong entityAddress,
        ClientEnemyHeroDescriptor descriptor,
        DateTimeOffset now,
        Dictionary<int, EnemyHeroMinimapMarker> liveMarkers,
        HashSet<ulong> activeTeleportNpesInSample)
    {
        if (!_memory.TryRead<int>(entityAddress + 0x578, out var propCount)
            || !_memory.TryRead<ulong>(entityAddress + 0x580, out var propList)
            || propCount is <= 0 or > 128
            || !IsUserPointer(propList))
        {
            return;
        }

        for (var i = 0; i < propCount; i++)
        {
            if (!TryReadPointer(propList + (ulong)(i * 0x28) + 0x18, out var npe))
            {
                continue;
            }

            _memory.TryRead<ulong>(npe + 0x20, out var collectionPtr);
            var vpcfPath = IsUserPointer(collectionPtr) ? TryReadParticleVpcfPath(collectionPtr) : string.Empty;
            if (vpcfPath.Length > 0
                && (vpcfPath.Contains("status_effect", StringComparison.OrdinalIgnoreCase)
                    || vpcfPath.Contains("/ui_", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var isTpStart = vpcfPath.Contains("teleport_start", StringComparison.OrdinalIgnoreCase);
            var isTpOrigin = !isTpStart && vpcfPath.Contains("teleport_origin", StringComparison.OrdinalIgnoreCase);
            var isTpEnd = !isTpStart && !isTpOrigin && vpcfPath.Contains("teleport_end", StringComparison.OrdinalIgnoreCase);
            if (isTpStart || isTpOrigin || isTpEnd)
            {
                if (TryReadTeleportParticleWorldOrigins(npe, collectionPtr, isTpEnd, out var tpOrigin, out var secondarySourceOrigin))
                {
                    RecordEnemyTeleportParticle(npe, descriptor.HeroIndex, descriptor.HeroName, tpOrigin, isTpEnd, now, activeTeleportNpesInSample);
                    if (isTpEnd && IsMeaningfulWorldPoint(secondarySourceOrigin))
                    {
                        RecordEnemyTeleportParticle(
                            npe ^ 0x5555_5555_5555_5555UL,
                            descriptor.HeroIndex,
                            descriptor.HeroName,
                            secondarySourceOrigin,
                            isDestination: false,
                            now,
                            activeTeleportNpesInSample);
                        ObserveEnemyHeroPositionCandidate(npe ^ 0x5555_5555_5555_5555UL, descriptor, secondarySourceOrigin, now, liveMarkers);
                    }
                    else if (!isTpEnd)
                    {
                        ObserveEnemyHeroPositionCandidate(npe, descriptor, tpOrigin, now, liveMarkers);
                    }
                }

                continue;
            }

            if (TryReadParticleEffectWorldOrigin(npe, vpcfPath, out var particleOrigin))
            {
                ObserveEnemyHeroPositionCandidate(npe, descriptor, particleOrigin, now, liveMarkers);
            }
        }
    }

    private void ObserveEnemyHeroPositionCandidate(
        ulong sourceKey,
        ClientEnemyHeroDescriptor descriptor,
        Vector3 worldOrigin,
        DateTimeOffset now,
        Dictionary<int, EnemyHeroMinimapMarker> liveMarkers)
    {
        var pos2D = new Vector2(worldOrigin.X, worldOrigin.Y);
        var wasObserved = _lastObservedParticleOrigins.TryGetValue(sourceKey, out var previousPos2D);
        var isNewOrMoved = !wasObserved || Vector2.DistanceSquared(previousPos2D, pos2D) > 1f;
        _lastObservedParticleOrigins[sourceKey] = pos2D;

        if (liveMarkers.ContainsKey(descriptor.HeroIndex))
        {
            return;
        }

        var shouldUpdate = false;
        if (_hasInitializedParticleBaseline)
        {
            shouldUpdate = isNewOrMoved || !_lastKnownEnemyHeroes.ContainsKey(descriptor.HeroIndex);
        }
        else
        {
            var differsFromFrozenScene = !descriptor.HasValidSceneOrigin
                || Vector2.DistanceSquared(pos2D, new Vector2(descriptor.SceneOrigin.X, descriptor.SceneOrigin.Y)) > 4f;
            shouldUpdate = !_lastKnownEnemyHeroes.ContainsKey(descriptor.HeroIndex) || differsFromFrozenScene;
        }

        if (shouldUpdate)
        {
            var worldZ = worldOrigin.Z is >= -512f and <= 4096f && MathF.Abs(worldOrigin.Z) > 1f
                ? worldOrigin.Z
                : descriptor.HasValidSceneOrigin
                    ? descriptor.SceneOrigin.Z
                    : 128f;
            _lastKnownEnemyHeroes[descriptor.HeroIndex] = new EnemyHeroMinimapMarker(
                descriptor.HeroIndex,
                descriptor.HeroName,
                worldOrigin.X,
                worldOrigin.Y,
                IsLive: true,
                WorldZ: worldZ,
                IsVisibleToLocalTeam: false);
            if (_hasInitializedParticleBaseline && isNewOrMoved)
            {
                _lastHeroLiveUpdateUtc[descriptor.HeroIndex] = now;
            }
        }
    }

    private bool TryResolveOwnerHeroIndex(
        uint handle,
        Dictionary<uint, int> handleToHeroIndex,
        Dictionary<int, int> indexToHeroIndex,
        out int heroIndex)
    {
        if (handleToHeroIndex.TryGetValue(handle, out heroIndex))
        {
            return true;
        }

        var entityIndex = (int)(handle & (uint)_offsets.EntityHandleIndexMask);
        return entityIndex > 0 && indexToHeroIndex.TryGetValue(entityIndex, out heroIndex);
    }

    private bool TryReadTeleportParticleWorldOrigins(
        ulong npe,
        ulong collectionPtr,
        bool isTpEnd,
        out Vector3 primaryOrigin,
        out Vector3 secondarySourceOrigin)
    {
        primaryOrigin = default;
        secondarySourceOrigin = default;
        if (!IsUserPointer(npe))
        {
            return false;
        }

        Vector3 sortOrigin = default;
        Vector3 bboxMin = default;
        Vector3 bboxMax = default;
        bool hasSortOrigin;
        bool hasBbox;

        if (_memory.TryReadBytes(npe, 0x98, out var npeBytes) && npeBytes.Length == 0x98)
        {
            sortOrigin = ReadVector3(npeBytes.AsSpan(0x40, 12));
            bboxMin = ReadVector3(npeBytes.AsSpan(0x7C, 12));
            bboxMax = ReadVector3(npeBytes.AsSpan(0x88, 12));
            if (!IsUserPointer(collectionPtr))
            {
                collectionPtr = BinaryPrimitives.ReadUInt64LittleEndian(npeBytes.AsSpan(0x20, 8));
            }

            hasSortOrigin = true;
            hasBbox = true;
        }
        else
        {
            hasSortOrigin = _memory.TryRead(npe + 0x40, out sortOrigin);
            hasBbox = _memory.TryRead(npe + 0x7C, out bboxMin) && _memory.TryRead(npe + 0x88, out bboxMax);
            if (!IsUserPointer(collectionPtr))
            {
                _memory.TryRead(npe + 0x20, out collectionPtr);
            }
        }

        var hasCp0 = TryReadParticleControlPoint0(collectionPtr, out var cp0);
        Vector3 bboxCenter = default;
        var hasValidBbox = hasBbox && TryComputeBoundingBoxCenter(bboxMin, bboxMax, maxSpan: 2200f, out bboxCenter);
        var validSortOrigin = hasSortOrigin && IsMeaningfulWorldPoint(sortOrigin);

        if (isTpEnd)
        {
            // In live Dota 2, teleport_end.vpcf stores the SOURCE in sortOrigin (npe+0x40)
            // and the DESTINATION in ControlPoint[0] (collection+0x1D0/+0x178) and bbox!
            if (hasCp0)
            {
                primaryOrigin = cp0;
                if (validSortOrigin
                    && Vector2.DistanceSquared(new Vector2(sortOrigin.X, sortOrigin.Y), new Vector2(cp0.X, cp0.Y)) > 200f * 200f)
                {
                    secondarySourceOrigin = sortOrigin;
                }

                return true;
            }

            if (hasValidBbox)
            {
                primaryOrigin = bboxCenter;
                if (validSortOrigin
                    && Vector2.DistanceSquared(new Vector2(sortOrigin.X, sortOrigin.Y), new Vector2(bboxCenter.X, bboxCenter.Y)) > 200f * 200f)
                {
                    secondarySourceOrigin = sortOrigin;
                }

                return true;
            }

            if (validSortOrigin)
            {
                primaryOrigin = sortOrigin;
                return true;
            }

            return false;
        }

        if (validSortOrigin)
        {
            primaryOrigin = sortOrigin;
            return true;
        }

        if (hasCp0)
        {
            primaryOrigin = cp0;
            return true;
        }

        if (hasValidBbox)
        {
            primaryOrigin = bboxCenter;
            return true;
        }

        return false;
    }

    private bool TryReadParticleControlPoint0(ulong collectionPtr, out Vector3 cp0)
    {
        cp0 = default;
        if (!IsUserPointer(collectionPtr))
        {
            return false;
        }

        if (TryReadPointer(collectionPtr + 0x1D0, out var controlPointsPtr))
        {
            if (_memory.TryRead<Vector3>(controlPointsPtr + 0x60, out cp0) && IsMeaningfulWorldPoint(cp0))
            {
                return true;
            }

            if (_memory.TryRead<Vector3>(controlPointsPtr, out cp0) && IsMeaningfulWorldPoint(cp0))
            {
                return true;
            }
        }

        if (TryReadPointer(collectionPtr + 0x178, out var altControlPointsPtr)
            && _memory.TryRead<Vector3>(altControlPointsPtr, out cp0)
            && IsMeaningfulWorldPoint(cp0))
        {
            return true;
        }

        cp0 = default;
        return false;
    }

    private static bool TryComputeBoundingBoxCenter(Vector3 bboxMin, Vector3 bboxMax, float maxSpan, out Vector3 center)
    {
        center = default;
        if (!IsValidWorldOrigin(bboxMin) || !IsValidWorldOrigin(bboxMax))
        {
            return false;
        }

        var minNearZero = MathF.Abs(bboxMin.X) <= 64f && MathF.Abs(bboxMin.Y) <= 64f;
        var maxNearZero = MathF.Abs(bboxMax.X) <= 64f && MathF.Abs(bboxMax.Y) <= 64f;
        if (maxNearZero && IsMeaningfulWorldPoint(bboxMin))
        {
            center = bboxMin;
            return true;
        }

        if (minNearZero && IsMeaningfulWorldPoint(bboxMax))
        {
            center = bboxMax;
            return true;
        }

        if (!minNearZero
            && !maxNearZero
            && MathF.Abs(bboxMax.X - bboxMin.X) <= maxSpan
            && MathF.Abs(bboxMax.Y - bboxMin.Y) <= maxSpan)
        {
            var candidate = (bboxMin + bboxMax) * 0.5f;
            if (IsMeaningfulWorldPoint(candidate))
            {
                center = candidate;
                return true;
            }
        }

        return false;
    }

    private bool TryReadParticleEffectWorldOrigin(ulong npe, string vpcfPath, out Vector3 origin)
    {
        origin = default;
        if (!IsUserPointer(npe))
        {
            return false;
        }

        Vector3 sortOrigin = default;
        Vector3 bboxMin = default;
        Vector3 bboxMax = default;
        ulong collectionPtr = 0;
        bool hasSortOrigin;
        bool hasBbox;

        if (_memory.TryReadBytes(npe, 0x98, out var npeBytes) && npeBytes.Length == 0x98)
        {
            sortOrigin = ReadVector3(npeBytes.AsSpan(0x40, 12));
            bboxMin = ReadVector3(npeBytes.AsSpan(0x7C, 12));
            bboxMax = ReadVector3(npeBytes.AsSpan(0x88, 12));
            collectionPtr = BinaryPrimitives.ReadUInt64LittleEndian(npeBytes.AsSpan(0x20, 8));
            hasSortOrigin = true;
            hasBbox = true;
        }
        else
        {
            hasSortOrigin = _memory.TryRead(npe + 0x40, out sortOrigin);
            hasBbox = _memory.TryRead(npe + 0x7C, out bboxMin) && _memory.TryRead(npe + 0x88, out bboxMax);
            _memory.TryRead(npe + 0x20, out collectionPtr);
        }

        if (hasSortOrigin && IsMeaningfulWorldPoint(sortOrigin))
        {
            origin = sortOrigin;
            return true;
        }

        // For debuff/buff particles whose sortOrigin is (0,0,0), do not fall back to CP0/bbox because CP0 can hold stale cast coordinates.
        if (vpcfPath.Length > 0 && IsVictimOrTargetParticle(vpcfPath))
        {
            return false;
        }

        // Prefer ControlPoint[0] (exact particle origin) before bounding-box fallback when sortOrigin is zero.
        if (TryReadParticleControlPoint0(collectionPtr, out var cp0))
        {
            origin = cp0;
            return true;
        }

        if (hasBbox && TryComputeBoundingBoxCenter(bboxMin, bboxMax, maxSpan: 1200f, out var bboxCenter))
        {
            origin = bboxCenter;
            return true;
        }

        return false;
    }

    private static Vector3 ReadVector3(ReadOnlySpan<byte> bytes) =>
        new(
            BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(0, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(4, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(8, 4)));

    private IEnumerable<EntityIdentityEntry> EnumerateEntityIdentities(ulong entitySystem)
    {
        if (!IsUserPointer(entitySystem))
        {
            yield break;
        }

        var entriesPerChunk = 1 << _offsets.EntityListChunkShift;
        var stride = _offsets.EntityListEntryStride;
        var maxChunks = (_offsets.EntityHandleIndexMask + 1) >> _offsets.EntityListChunkShift;
        if (maxChunks <= 0 || maxChunks > 64)
        {
            maxChunks = 32;
        }

        for (var chunkIndex = 0; chunkIndex < maxChunks; chunkIndex++)
        {
            var chunkPointerAddress = entitySystem
                + (ulong)_offsets.EntityListFirstChunkOffset
                + (ulong)(chunkIndex * _offsets.EntityListChunkPointerStride);
            if (!TryReadPointer(chunkPointerAddress, out var chunkAddress))
            {
                continue;
            }

            if (stride >= 0x38
                && _memory.TryReadBytes(chunkAddress, entriesPerChunk * stride, out var chunkBytes)
                && chunkBytes.Length == entriesPerChunk * stride)
            {
                for (var withinChunk = 0; withinChunk < entriesPerChunk; withinChunk++)
                {
                    var offset = withinChunk * stride;
                    var entityAddress = BinaryPrimitives.ReadUInt64LittleEndian(chunkBytes.AsSpan(offset, sizeof(ulong)));
                    if (!IsUserPointer(entityAddress))
                    {
                        continue;
                    }

                    var entityIndex = (chunkIndex << _offsets.EntityListChunkShift) | withinChunk;
                    var identityAddress = chunkAddress + (ulong)offset;
                    var handle = BinaryPrimitives.ReadUInt32LittleEndian(chunkBytes.AsSpan(offset + _offsets.EntityIdentityHandle, sizeof(uint)));
                    var flags = BinaryPrimitives.ReadUInt32LittleEndian(chunkBytes.AsSpan(offset + 0x30, sizeof(uint)));
                    yield return new EntityIdentityEntry(entityIndex, identityAddress, entityAddress, handle, flags);
                }
            }
            else
            {
                for (var withinChunk = 0; withinChunk < entriesPerChunk; withinChunk++)
                {
                    var identityAddress = chunkAddress + (ulong)(withinChunk * stride);
                    if (!TryReadPointer(identityAddress, out var entityAddress))
                    {
                        continue;
                    }

                    var entityIndex = (chunkIndex << _offsets.EntityListChunkShift) | withinChunk;
                    _memory.TryRead<uint>(identityAddress + (ulong)_offsets.EntityIdentityHandle, out var handle);
                    _memory.TryRead<uint>(identityAddress + 0x30, out var flags);
                    yield return new EntityIdentityEntry(entityIndex, identityAddress, entityAddress, handle, flags);
                }
            }
        }
    }

    private bool TryReadHeroShortName(ulong entityAddress, out string shortName)
    {
        shortName = string.Empty;
        if (!TryReadPointer(entityAddress + (ulong)_offsets.EntityInstanceIdentity, out var identity))
        {
            return false;
        }

        const string HeroPrefix = "npc_dota_hero_";
        foreach (var stringOffset in new ulong[] { 0x20, 0x18, 0x28 })
        {
            if (TryReadPointer(identity + stringOffset, out var namePtr)
                && TryReadAsciiIdentifier(namePtr, out var rawName)
                && rawName.StartsWith(HeroPrefix, StringComparison.OrdinalIgnoreCase)
                && rawName.Length > HeroPrefix.Length
                && !rawName.StartsWith("npc_dota_hero_announcer", StringComparison.OrdinalIgnoreCase))
            {
                shortName = rawName.ToLowerInvariant();
                return true;
            }
        }

        return false;
    }

    private static bool IsValidWorldOrigin(Vector3 origin) =>
        float.IsFinite(origin.X)
        && float.IsFinite(origin.Y)
        && float.IsFinite(origin.Z)
        && MathF.Abs(origin.X) <= 16384f
        && MathF.Abs(origin.Y) <= 16384f
        && (MathF.Abs(origin.X) > 0.01f || MathF.Abs(origin.Y) > 0.01f || MathF.Abs(origin.Z) > 0.01f);

    private static bool IsMeaningfulWorldPoint(Vector3 point) =>
        IsValidWorldOrigin(point)
        && (MathF.Abs(point.X) > 64f || MathF.Abs(point.Y) > 64f)
        && MathF.Abs(point.X) < 16000f
        && MathF.Abs(point.Y) < 16000f;

    private bool IsLocalHeroInEnemySentryRange(
        ulong teamDataHandleArray,
        ulong entitySystem,
        LocalPlayerContext local,
        int enemyTeam,
        IReadOnlyList<EnemyWardMarker> enemyWards)
    {
        if (!IsUserPointer(local.HeroAddress)
            || entitySystem == 0
            || local.LocalTeam is < 2 or > 14
            || enemyTeam is < 2 or > 14)
        {
            return false;
        }

        if (_memory.TryRead<byte>(local.HeroAddress + (ulong)_offsets.BaseEntityLifeState, out var localLifeState)
            && localLifeState != 0)
        {
            return false;
        }

        var manager = local.HeroAddress + (ulong)_offsets.BaseNpcModifierManager;
        if (_memory.TryRead<ulong>(manager + 0x08, out var managerOwner)
            && managerOwner == local.HeroAddress
            && _memory.TryRead<int>(manager + 0x10, out var modifierCount)
            && _memory.TryRead<ulong>(manager + 0x18, out var modifierArray)
            && _memory.TryRead<int>(manager + 0x20, out var modifierCapacity)
            && modifierCount is > 0 and <= 256
            && modifierCapacity >= modifierCount
            && modifierCapacity <= 4096
            && IsUserPointer(modifierArray)
            && _memory.TryReadBytes(modifierArray, modifierCount * sizeof(ulong), out var slotBytes)
            && slotBytes.Length == modifierCount * sizeof(ulong))
        {
            for (var i = 0; i < modifierCount; i++)
            {
                var buffAddress = BinaryPrimitives.ReadUInt64LittleEndian(slotBytes.AsSpan(i * sizeof(ulong), sizeof(ulong)));
                if (!IsUserPointer(buffAddress)
                    || !_memory.TryReadBytes(buffAddress, 0xA0, out var buffBytes)
                    || buffBytes.Length != 0xA0)
                {
                    continue;
                }

                var buffManager = BinaryPrimitives.ReadUInt64LittleEndian(buffBytes.AsSpan(0x30, 8));
                var flags = buffBytes[0x9E];
                if (buffManager != manager || (flags & 0x04) != 0)
                {
                    continue;
                }

                var namePtr = BinaryPrimitives.ReadUInt64LittleEndian(buffBytes.AsSpan(0x28, 8));
                if (!IsUserPointer(namePtr)
                    || !TryReadAsciiIdentifier(namePtr, out var buffName)
                    || !string.Equals(buffName, "modifier_truesight", StringComparison.Ordinal))
                {
                    continue;
                }

                var casterHandle = BinaryPrimitives.ReadUInt32LittleEndian(buffBytes.AsSpan(0x68, 4));
                var cachedTeam = BinaryPrimitives.ReadInt32LittleEndian(buffBytes.AsSpan(0x94, 4));
                if (casterHandle == local.HeroHandle)
                {
                    continue;
                }

                if (casterHandle is not (0 or uint.MaxValue or 0xFFFF_FFFEu))
                {
                    var casterEntity = _entities.ResolveByHandle(entitySystem, casterHandle);
                    if (IsUserPointer(casterEntity)
                        && _memory.TryRead<byte>(casterEntity + (ulong)_offsets.BaseEntityTeamNumber, out var casterTeam))
                    {
                        if (casterTeam == enemyTeam)
                        {
                            return true;
                        }
                    }
                    else if (cachedTeam != local.LocalTeam)
                    {
                        // Allied units/wards are always present in the client entity table; an unresolvable
                        // valid caster handle on modifier_truesight comes from an enemy ward/unit in Fog of War.
                        return true;
                    }
                }
                else if (cachedTeam != local.LocalTeam)
                {
                    // Un-dewarded enemy Sentry Wards in Fog of War apply modifier_truesight with
                    // casterHandle == 0xFFFFFFFF and cachedTeam == 0 (DOTA_TEAM_NOTEAM).
                    return true;
                }
            }
        }

        // Also check known/cached/visible enemy Sentry Wards within 1050 radius of the local hero.
        const float SentryTrueSightRadiusSq = 1050f * 1050f;
        const int VisibilityBitmapBytes = 256 * sizeof(ulong);
        if (TryReadPointer(local.HeroAddress + (ulong)_offsets.BaseEntityGameSceneNode, out var localSceneNode)
            && _memory.TryRead<Vector3>(localSceneNode + (ulong)_offsets.GameSceneNodeAbsOrigin, out var localHeroOrigin))
        {
            for (var i = 0; i < enemyWards.Count; i++)
            {
                var ward = enemyWards[i];
                if (!ward.IsSentry)
                {
                    continue;
                }

                var dx = localHeroOrigin.X - ward.WorldX;
                var dy = localHeroOrigin.Y - ward.WorldY;
                if ((dx * dx) + (dy * dy) <= SentryTrueSightRadiusSq)
                {
                    return true;
                }
            }

            if (teamDataHandleArray != 0
                && _memory.TryRead<uint>(teamDataHandleArray + (ulong)(local.LocalTeam * sizeof(uint)), out var ownTeamHandle)
                && ownTeamHandle is not (0 or uint.MaxValue or 0xFFFF_FFFEu))
            {
                var ownTeamDataAddress = _entities.ResolveByHandle(entitySystem, ownTeamHandle);
                if (IsUserPointer(ownTeamDataAddress)
                    && _memory.TryReadBytes(
                        ownTeamDataAddress + (ulong)_offsets.DataNonSpectatorNpcVisibleState,
                        VisibilityBitmapBytes,
                        out var bitmapBytes)
                    && bitmapBytes.Length == VisibilityBitmapBytes)
                {
                    for (var wordIndex = 0; wordIndex < 256; wordIndex++)
                    {
                        var word = BinaryPrimitives.ReadUInt64LittleEndian(bitmapBytes.AsSpan(wordIndex * sizeof(ulong), sizeof(ulong)));
                        while (word != 0)
                        {
                            var bitIndex = BitOperations.TrailingZeroCount(word);
                            word &= word - 1;
                            var entityIndex = (wordIndex * 64) + bitIndex;
                            if (entityIndex == local.HeroEntityIndex)
                            {
                                continue;
                            }

                            var entityAddress = _entities.ResolveByIndex(entitySystem, entityIndex);
                            if (!IsUserPointer(entityAddress)
                                || !_memory.TryRead<byte>(entityAddress + (ulong)_offsets.BaseEntityTeamNumber, out var entityTeam)
                                || entityTeam != enemyTeam
                                || !_memory.TryRead<byte>(entityAddress + (ulong)_offsets.BaseEntityLifeState, out var entityLifeState)
                                || entityLifeState != 0
                                || !TryReadPointer(entityAddress + (ulong)_offsets.BaseEntityGameSceneNode, out var enemySceneNode)
                                || !_memory.TryRead<Vector3>(enemySceneNode + (ulong)_offsets.GameSceneNodeAbsOrigin, out var enemyOrigin))
                            {
                                continue;
                            }

                            var dx = localHeroOrigin.X - enemyOrigin.X;
                            var dy = localHeroOrigin.Y - enemyOrigin.Y;
                            if ((dx * dx) + (dy * dy) > SentryTrueSightRadiusSq)
                            {
                                continue;
                            }

                            if ((TryReadWardType(entityAddress, out var isSentryWard) && isSentryWard)
                                || EntityHasModifier(entityAddress, "modifier_item_ward_true_sight"))
                            {
                                return true;
                            }
                        }
                    }
                }
            }
        }

        return false;
    }

    private bool EntityHasModifier(ulong entityAddress, string targetModifierName)
    {
        var manager = entityAddress + (ulong)_offsets.BaseNpcModifierManager;
        if (!_memory.TryRead<ulong>(manager + 0x08, out var managerOwner)
            || managerOwner != entityAddress
            || !_memory.TryRead<int>(manager + 0x10, out var modifierCount)
            || !_memory.TryRead<ulong>(manager + 0x18, out var modifierArray)
            || !_memory.TryRead<int>(manager + 0x20, out var modifierCapacity)
            || modifierCount is <= 0 or > 64
            || modifierCapacity < modifierCount
            || modifierCapacity > 4096
            || !IsUserPointer(modifierArray)
            || !_memory.TryReadBytes(modifierArray, modifierCount * sizeof(ulong), out var slotBytes)
            || slotBytes.Length != modifierCount * sizeof(ulong))
        {
            return false;
        }

        for (var i = 0; i < modifierCount; i++)
        {
            var buffAddress = BinaryPrimitives.ReadUInt64LittleEndian(slotBytes.AsSpan(i * sizeof(ulong), sizeof(ulong)));
            if (!IsUserPointer(buffAddress)
                || !_memory.TryReadBytes(buffAddress, 0xA0, out var buffBytes)
                || buffBytes.Length != 0xA0)
            {
                continue;
            }

            var buffManager = BinaryPrimitives.ReadUInt64LittleEndian(buffBytes.AsSpan(0x30, 8));
            var flags = buffBytes[0x9E];
            if (buffManager != manager || (flags & 0x04) != 0)
            {
                continue;
            }

            var namePtr = BinaryPrimitives.ReadUInt64LittleEndian(buffBytes.AsSpan(0x28, 8));
            if (IsUserPointer(namePtr)
                && TryReadAsciiIdentifier(namePtr, out var buffName)
                && string.Equals(buffName, targetModifierName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryReadLocalServerHeroVisibility(
        int? processId,
        long? attachmentGeneration,
        LocalPlayerContext local,
        int enemyTeam,
        out bool isVisible,
        out int visibilityMask,
        out string detail)
    {
        isVisible = false;
        visibilityMask = 0;
        detail = string.Empty;

        if (processId is not int pid
            || !TryResolveServerEntitySystemGlobal(pid, attachmentGeneration, out var serverEntitySystemGlobal)
            || !TryReadPointer(serverEntitySystemGlobal, out var serverEntitySystem))
        {
            return false;
        }

        var serverHero = _entities.ResolveByIndex(serverEntitySystem, local.HeroEntityIndex);
        if (!IsUserPointer(serverHero)
            || !_memory.TryRead<ulong>(serverHero + (ulong)_offsets.EntityInstanceIdentity, out var serverIdentity)
            || !IsUserPointer(serverIdentity)
            || !_memory.TryRead<uint>(serverIdentity + (ulong)_offsets.EntityIdentityHandle, out var serverHandle)
            || (int)(serverHandle & (uint)_offsets.EntityHandleIndexMask) != local.HeroEntityIndex
            || _entities.ResolveByHandle(serverEntitySystem, serverHandle) != serverHero)
        {
            return false;
        }

        if (!_memory.TryRead<byte>(serverHero + (ulong)_offsets.ServerBaseEntityTeamNumber, out var serverTeam)
            || serverTeam != local.LocalTeam
            || !_memory.TryRead<int>(serverHero + (ulong)_offsets.ServerBaseModelEntityTeamVisibilityBitmask, out var rawServerMask)
            || (rawServerMask & ~0x7FFF) != 0)
        {
            return false;
        }

        if (!TryReadPointer(serverEntitySystemGlobal, out var confirmedServerEntitySystem)
            || confirmedServerEntitySystem != serverEntitySystem
            || _entities.ResolveByHandle(serverEntitySystem, serverHandle) != serverHero
            || !_memory.TryRead<byte>(serverHero + (ulong)_offsets.ServerBaseEntityTeamNumber, out var confirmedServerTeam)
            || confirmedServerTeam != local.LocalTeam)
        {
            return false;
        }

        visibilityMask = rawServerMask;
        isVisible = (rawServerMask & (1 << enemyTeam)) != 0;
        detail = isVisible
            ? $"Local-host server entity #{local.HeroEntityIndex} visibility bitmask (0x{unchecked((uint)rawServerMask):X8}) reports the local hero visible to enemy team {enemyTeam}."
            : $"Local-host server entity #{local.HeroEntityIndex} visibility bitmask (0x{unchecked((uint)rawServerMask):X8}) reports the local hero hidden from enemy team {enemyTeam}.";
        return true;
    }

    private bool TryReadClientOnlineHeroVisibility(
        int? processId,
        long? attachmentGeneration,
        ulong teamDataHandleArray,
        ulong entitySystem,
        LocalPlayerContext local,
        int enemyTeam,
        out bool isVisible,
        out string detail,
        out bool isHeroEligibleForWardVision)
    {
        isVisible = false;
        detail = string.Empty;
        isHeroEligibleForWardVision = false;

        if (!IsUserPointer(local.HeroAddress)
            || teamDataHandleArray == 0
            || entitySystem == 0
            || local.LocalTeam is < 2 or > 14
            || enemyTeam is < 2 or > 14)
        {
            return false;
        }

        // Validate that local.HeroAddress has an initialized CDOTA_ModifierManager whose owner points back to local.HeroAddress.
        var manager = local.HeroAddress + (ulong)_offsets.BaseNpcModifierManager;
        if (!_memory.TryRead<ulong>(manager + 0x08, out var managerOwner)
            || !_memory.TryRead<int>(manager + 0x10, out var modifierCount)
            || !_memory.TryRead<ulong>(manager + 0x18, out var modifierArray)
            || !_memory.TryRead<int>(manager + 0x20, out var modifierCapacity))
        {
            return false;
        }

        if (managerOwner != local.HeroAddress
            || modifierCount is < 0 or > 256
            || modifierCapacity < modifierCount
            || modifierCapacity > 4096)
        {
            return false;
        }

        // Require the local player's own team C_DOTA_DataNonSpectator entity to be present and valid.
        var ownTeamHandleAddress = teamDataHandleArray + (ulong)(local.LocalTeam * sizeof(uint));
        if (!_memory.TryRead<uint>(ownTeamHandleAddress, out var ownTeamHandle)
            || ownTeamHandle is 0 or uint.MaxValue or 0xFFFF_FFFEu)
        {
            return false;
        }

        var ownTeamDataAddress = _entities.ResolveByHandle(entitySystem, ownTeamHandle);
        if (!IsUserPointer(ownTeamDataAddress)
            || !_memory.TryRead<byte>(ownTeamDataAddress + (ulong)_offsets.BaseEntityTeamNumber, out var ownTeamNumber)
            || ownTeamNumber != local.LocalTeam)
        {
            return false;
        }

        if (!_memory.TryRead<byte>(local.HeroAddress + (ulong)_offsets.BaseEntityLifeState, out var localLifeState)
            || !_memory.TryRead<float>(local.HeroAddress + (ulong)_offsets.BaseNpcInvisibilityLevel, out var invisLevel)
            || !_memory.TryRead<ulong>(local.HeroAddress + (ulong)_offsets.BaseNpcUnitState64, out var unitState64))
        {
            return false;
        }

        // In the 2026-10-20 client.dll, TrueSightMask/ValidMask/FowPositionMask/ValidMask sit at manager + 0x380.
        ushort trueSightMask = 0;
        ushort trueSightValidMask = 0;
        ushort fowPositionMask = 0;
        ushort fowPositionValidMask = 0;
        if (_memory.TryReadBytes(manager + 0x380, 8, out var teamCacheBytes) && teamCacheBytes.Length == 8)
        {
            trueSightMask = BinaryPrimitives.ReadUInt16LittleEndian(teamCacheBytes.AsSpan(0, 2));
            trueSightValidMask = BinaryPrimitives.ReadUInt16LittleEndian(teamCacheBytes.AsSpan(2, 2));
            fowPositionMask = BinaryPrimitives.ReadUInt16LittleEndian(teamCacheBytes.AsSpan(4, 2));
            fowPositionValidMask = BinaryPrimitives.ReadUInt16LittleEndian(teamCacheBytes.AsSpan(6, 2));
        }

        var enemyBit = 1 << enemyTeam;
        // TrueSight only counters invisibility when an enemy vision source sees the hero; it does NOT grant FoW vision by itself.
        var enemyHasTrueSight = (trueSightValidMask & enemyBit) != 0 && (trueSightMask & enemyBit) != 0;
        var enemyHasFowPosition = (fowPositionValidMask & enemyBit) != 0 && (fowPositionMask & enemyBit) != 0;

        const ulong ModifierStateInvisible = 1UL << 7;
        const ulong ModifierStateProvidesVision = 1UL << 10;
        const ulong ModifierStateTrueSightImmune = 1UL << 29;

        var hasSlarkPassive = false;
        var hasSlarkPassiveRegen = false;
        string? enemyRevealModifier = null;

        if (modifierCount > 0 && IsUserPointer(modifierArray)
            && _memory.TryReadBytes(modifierArray, modifierCount * sizeof(ulong), out var slotBytes)
            && slotBytes.Length == modifierCount * sizeof(ulong))
        {
            for (var i = 0; i < modifierCount; i++)
            {
                var buffAddress = BinaryPrimitives.ReadUInt64LittleEndian(slotBytes.AsSpan(i * sizeof(ulong), sizeof(ulong)));
                if (!IsUserPointer(buffAddress)
                    || !_memory.TryReadBytes(buffAddress, 0xA0, out var buffBytes)
                    || buffBytes.Length != 0xA0)
                {
                    continue;
                }

                var buffManager = BinaryPrimitives.ReadUInt64LittleEndian(buffBytes.AsSpan(0x30, 8));
                var flags = buffBytes[0x9E];
                if (buffManager != manager || (flags & 0x04) != 0)
                {
                    continue;
                }

                var namePtr = BinaryPrimitives.ReadUInt64LittleEndian(buffBytes.AsSpan(0x28, 8));
                if (!IsUserPointer(namePtr) || !TryReadAsciiIdentifier(namePtr, out var buffName))
                {
                    continue;
                }

                if (string.Equals(buffName, "modifier_slark_shadow_dance_passive", StringComparison.Ordinal))
                {
                    hasSlarkPassive = true;
                }
                else if (string.Equals(buffName, "modifier_slark_shadow_dance_passive_regen", StringComparison.Ordinal))
                {
                    hasSlarkPassiveRegen = true;
                }

                var casterHandle = BinaryPrimitives.ReadUInt32LittleEndian(buffBytes.AsSpan(0x68, 4));
                var cachedTeam = BinaryPrimitives.ReadInt32LittleEndian(buffBytes.AsSpan(0x94, 4));
                var isEnemyModifier = false;
                if (casterHandle != local.HeroHandle)
                {
                    if (casterHandle is not (0 or uint.MaxValue or 0xFFFF_FFFEu))
                    {
                        var casterEntity = _entities.ResolveByHandle(entitySystem, casterHandle);
                        if (IsUserPointer(casterEntity)
                            && _memory.TryRead<byte>(casterEntity + (ulong)_offsets.BaseEntityTeamNumber, out var casterTeam))
                        {
                            isEnemyModifier = casterTeam == enemyTeam;
                        }
                        else if (cachedTeam != local.LocalTeam)
                        {
                            isEnemyModifier = cachedTeam == enemyTeam
                                || IsEnemyTrueSightModifier(buffName)
                                || IsEnemyFowRevealModifier(buffName);
                        }
                    }
                    else if (cachedTeam != local.LocalTeam)
                    {
                        isEnemyModifier = cachedTeam == enemyTeam
                            || IsEnemyTrueSightModifier(buffName)
                            || IsEnemyFowRevealModifier(buffName);
                    }
                }

                if (isEnemyModifier)
                {
                    if (IsEnemyTrueSightModifier(buffName))
                    {
                        enemyHasTrueSight = true;
                    }

                    if (IsEnemyFowRevealModifier(buffName))
                    {
                        enemyRevealModifier ??= buffName;
                    }
                }
            }
        }

        if (hasSlarkPassive && localLifeState == 0)
        {
            isVisible = !hasSlarkPassiveRegen;
            detail = isVisible
                ? $"Client online visibility: Slark Shadow Dance passive regen is inactive on hero #{local.HeroEntityIndex} (visible to enemy team {enemyTeam})."
                : $"Client online visibility: Slark Shadow Dance passive regen is active on hero #{local.HeroEntityIndex} (hidden from enemy team {enemyTeam}).";
            return true;
        }

        var isTrueSightImmune = (unitState64 & ModifierStateTrueSightImmune) != 0;
        var isHeroInvisible = ((unitState64 & ModifierStateInvisible) != 0
            || (float.IsFinite(invisLevel) && invisLevel >= 0.99f))
            && (!enemyHasTrueSight || isTrueSightImmune);
        isHeroEligibleForWardVision = localLifeState == 0 && !isHeroInvisible;

        if (!isHeroInvisible && (enemyHasFowPosition || (unitState64 & ModifierStateProvidesVision) != 0 || enemyRevealModifier is not null))
        {
            isVisible = true;
            var reason = enemyRevealModifier is not null
                ? $"modifier '{enemyRevealModifier}'"
                : "provides-vision state";
            detail = $"Client online visibility: local hero #{local.HeroEntityIndex} is revealed to enemy team {enemyTeam} via {reason}.";
            return true;
        }

        if (localLifeState == 0
            && !isHeroInvisible
            && TryReadPointer(local.HeroAddress + (ulong)_offsets.BaseEntityGameSceneNode, out var localSceneNode)
            && _memory.TryRead<Vector3>(localSceneNode + (ulong)_offsets.GameSceneNodeAbsOrigin, out var localHeroOrigin))
        {
            ClientFogOcclusionGrid fogGrid = default;
            var hasClientModule = _memory.TryGetModule("client.dll", out var clientModule);
            var hasFogOcclusion = processId is int pid
                && hasClientModule
                && TryReadClientFogOcclusionGrid(pid, attachmentGeneration, clientModule, out fogGrid);

            const int VisibilityBitmapBytes = 256 * sizeof(ulong);
            if (_memory.TryReadBytes(
                    ownTeamDataAddress + (ulong)_offsets.DataNonSpectatorNpcVisibleState,
                    VisibilityBitmapBytes,
                    out var bitmapBytes)
                && bitmapBytes.Length == VisibilityBitmapBytes)
            {
                for (var wordIndex = 0; wordIndex < 256; wordIndex++)
                {
                    var word = BinaryPrimitives.ReadUInt64LittleEndian(bitmapBytes.AsSpan(wordIndex * sizeof(ulong), sizeof(ulong)));
                    while (word != 0)
                    {
                        var bitIndex = BitOperations.TrailingZeroCount(word);
                        word &= word - 1;
                        var entityIndex = (wordIndex * 64) + bitIndex;
                        if (entityIndex == local.HeroEntityIndex)
                        {
                            continue;
                        }

                        var entityAddress = _entities.ResolveByIndex(entitySystem, entityIndex);
                        if (!IsUserPointer(entityAddress)
                            || !_memory.TryRead<byte>(entityAddress + (ulong)_offsets.BaseEntityTeamNumber, out var entityTeam)
                            || entityTeam != enemyTeam
                            || !_memory.TryRead<byte>(entityAddress + (ulong)_offsets.BaseEntityLifeState, out var entityLifeState)
                            || entityLifeState != 0)
                        {
                            continue;
                        }

                        var isWard = TryReadWardType(entityAddress, out var isSentryWard);
                        if (!isWard
                            && TryReadPointer(entityAddress + (ulong)_offsets.EntityInstanceIdentity, out var entIdentity)
                            && _memory.TryRead<uint>(entIdentity + 0x30, out var entFlags)
                            && (entFlags & 0x80u) != 0)
                        {
                            continue;
                        }

                        // In a real client.dll process, ensure the entity is an actual C_DOTA_BaseNPC (its embedded modifier manager points back to entityAddress).
                        if (hasClientModule
                            && (!_memory.TryRead<ulong>(entityAddress + (ulong)_offsets.BaseNpcModifierManager + 0x08, out var entityMgrOwner)
                                || entityMgrOwner != entityAddress))
                        {
                            continue;
                        }

                        if (!TryReadPointer(entityAddress + (ulong)_offsets.BaseEntityGameSceneNode, out var enemySceneNode)
                            || !_memory.TryRead<Vector3>(enemySceneNode + (ulong)_offsets.GameSceneNodeAbsOrigin, out var enemyOrigin))
                        {
                            continue;
                        }

                        // Ground enemy units on lower elevation cannot see up into highground Fog of War.
                        if (localHeroOrigin.Z > enemyOrigin.Z + 64f)
                        {
                            continue;
                        }

                        _memory.TryRead<int>(entityAddress + (ulong)_offsets.BaseNpcDayTimeVisionRange, out var dayVision);
                        _memory.TryRead<int>(entityAddress + (ulong)_offsets.BaseNpcNightTimeVisionRange, out var nightVision);
                        var visionRange = dayVision is > 0 and <= 4000
                            ? dayVision
                            : nightVision is > 0 and <= 4000
                                ? nightVision
                                : isWard && !isSentryWard
                                    ? 1600
                                    : 0;
                        if (visionRange <= 0)
                        {
                            continue;
                        }

                        var dx = localHeroOrigin.X - enemyOrigin.X;
                        var dy = localHeroOrigin.Y - enemyOrigin.Y;
                        var distanceSq = (dx * dx) + (dy * dy);
                        if (distanceSq > (float)visionRange * visionRange)
                        {
                            continue;
                        }

                        if (hasFogOcclusion && !HasUnobstructedLineOfSight(fogGrid, enemyOrigin, localHeroOrigin))
                        {
                            continue;
                        }

                        isVisible = true;
                        detail = $"Client online visibility: active enemy entity #{entityIndex} (vision {visionRange}) has unobstructed sight ({MathF.Sqrt(distanceSq):F0}) of local hero #{local.HeroEntityIndex}.";
                        return true;
                    }
                }
            }

            // Also check stationary enemy Observer Wards (even when dormant / inBm == False) and non-dormant enemy NPCs/buildings (e.g. Towers) in the entity list.
            foreach (var entry in EnumerateEntityIdentities(entitySystem))
            {
                if (entry.EntityIndex <= 0 || entry.EntityIndex == local.HeroEntityIndex)
                {
                    continue;
                }

                var entityAddress = entry.EntityAddress;
                if (!_memory.TryRead<byte>(entityAddress + (ulong)_offsets.BaseEntityTeamNumber, out var entityTeam)
                    || entityTeam != enemyTeam
                    || !_memory.TryRead<byte>(entityAddress + (ulong)_offsets.BaseEntityLifeState, out var entityLifeState)
                    || entityLifeState != 0)
                {
                    continue;
                }

                var isWard = TryReadWardType(entityAddress, out var isSentryWard);
                if (!isWard && (entry.Flags & 0x80u) != 0)
                {
                    continue;
                }

                if (isWard && isSentryWard)
                {
                    continue;
                }

                if (hasClientModule
                    && !isWard
                    && (!_memory.TryRead<ulong>(entityAddress + (ulong)_offsets.BaseNpcModifierManager + 0x08, out var entityMgrOwner)
                        || entityMgrOwner != entityAddress))
                {
                    continue;
                }

                if (!TryReadPointer(entityAddress + (ulong)_offsets.BaseEntityGameSceneNode, out var enemySceneNode)
                    || !_memory.TryRead<Vector3>(enemySceneNode + (ulong)_offsets.GameSceneNodeAbsOrigin, out var enemyOrigin)
                    || !IsValidWorldOrigin(enemyOrigin))
                {
                    continue;
                }

                if (localHeroOrigin.Z > enemyOrigin.Z + 64f)
                {
                    continue;
                }

                _memory.TryRead<int>(entityAddress + (ulong)_offsets.BaseNpcDayTimeVisionRange, out var dayVision);
                _memory.TryRead<int>(entityAddress + (ulong)_offsets.BaseNpcNightTimeVisionRange, out var nightVision);
                var visionRange = dayVision is > 0 and <= 4000
                    ? dayVision
                    : nightVision is > 0 and <= 4000
                        ? nightVision
                        : isWard
                            ? 1600
                            : 0;
                if (visionRange <= 0)
                {
                    continue;
                }

                var dx = localHeroOrigin.X - enemyOrigin.X;
                var dy = localHeroOrigin.Y - enemyOrigin.Y;
                var distanceSq = (dx * dx) + (dy * dy);
                if (distanceSq > (float)visionRange * visionRange)
                {
                    continue;
                }

                if (hasFogOcclusion && !HasUnobstructedLineOfSight(fogGrid, enemyOrigin, localHeroOrigin))
                {
                    continue;
                }

                isVisible = true;
                detail = $"Client online visibility: active enemy entity #{entry.EntityIndex} (vision {visionRange}) has unobstructed sight ({MathF.Sqrt(distanceSq):F0}) of local hero #{local.HeroEntityIndex}.";
                return true;
            }
        }

        isVisible = false;
        detail = isHeroInvisible
            ? $"Client online visibility: local hero #{local.HeroEntityIndex} is invisible without enemy true sight."
            : $"Client online visibility: no active enemy vision source or reveal modifier has sight of local hero #{local.HeroEntityIndex}.";
        return true;
    }

    private bool TryCheckEnemyObserverWardVisibility(
        int? processId,
        long? attachmentGeneration,
        LocalPlayerContext local,
        IReadOnlyList<EnemyWardMarker> enemyWards,
        out string detail)
    {
        detail = string.Empty;
        if (enemyWards.Count == 0
            || !TryReadPointer(local.HeroAddress + (ulong)_offsets.BaseEntityGameSceneNode, out var localSceneNode)
            || !_memory.TryRead<Vector3>(localSceneNode + (ulong)_offsets.GameSceneNodeAbsOrigin, out var localHeroOrigin))
        {
            return false;
        }

        ClientFogOcclusionGrid fogGrid = default;
        var hasClientModule = _memory.TryGetModule("client.dll", out var clientModule);
        var hasFogOcclusion = processId is int pid
            && hasClientModule
            && TryReadClientFogOcclusionGrid(pid, attachmentGeneration, clientModule, out fogGrid);

        for (var i = 0; i < enemyWards.Count; i++)
        {
            var ward = enemyWards[i];
            if (ward.IsSentry)
            {
                continue;
            }

            if (localHeroOrigin.Z > ward.WorldZ + 64f)
            {
                continue;
            }

            var visionRange = ward.Radius > 0f ? ward.Radius : 1600f;
            var dx = localHeroOrigin.X - ward.WorldX;
            var dy = localHeroOrigin.Y - ward.WorldY;
            var distanceSq = (dx * dx) + (dy * dy);
            if (distanceSq > visionRange * visionRange)
            {
                continue;
            }

            var wardOrigin = new Vector3(ward.WorldX, ward.WorldY, ward.WorldZ);
            if (hasFogOcclusion && !HasUnobstructedLineOfSight(fogGrid, wardOrigin, localHeroOrigin))
            {
                continue;
            }

            detail = $"Client online visibility: enemy observer ward #{ward.EntityIndex} (vision {visionRange:F0}) has unobstructed sight ({MathF.Sqrt(distanceSq):F0}) of local hero #{local.HeroEntityIndex}.";
            return true;
        }

        return false;
    }

    private static bool IsEnemyTrueSightModifier(string modifierName) =>
        modifierName is
            "modifier_truesight"
            or "modifier_item_dustofappearance"
            or "modifier_bounty_hunter_track"
            or "modifier_slardar_amplify_damage"
            or "modifier_sniper_assassinate";

    private static bool IsEnemyFowRevealModifier(string modifierName) =>
        modifierName is
            "modifier_truesight"
            or "modifier_item_dustofappearance"
            or "modifier_bounty_hunter_track"
            or "modifier_slardar_amplify_damage"
            or "modifier_bloodseeker_thirst_vision"
            or "modifier_spirit_breaker_charge_of_darkness_vision"
            or "modifier_sniper_assassinate";

    private bool TryReadClientFogOcclusionGrid(
        int processId,
        long? attachmentGeneration,
        ProcessModuleSnapshot clientModule,
        out ClientFogOcclusionGrid grid)
    {
        grid = default;
        var cacheKey = new ClientFogCacheKey(
            processId,
            attachmentGeneration,
            clientModule.BaseAddress,
            clientModule.Size);
        ulong fogSystemAddress = 0;
        lock (_serverGate)
        {
            if (attachmentGeneration is not null
                && _clientFogCacheKey == cacheKey
                && _cachedClientFogSystemAddress != 0
                && (_memory as IProcessAttachmentGeneration)?.AttachmentGeneration == attachmentGeneration)
            {
                fogSystemAddress = _cachedClientFogSystemAddress;
            }
        }

        if (fogSystemAddress == 0)
        {
            if (!ModulePatternScanner.TryResolveRipRelativeAddress(
                    _memory,
                    clientModule,
                    ClientFogOfWarSystemPattern,
                    displacementOffset: 6,
                    instructionLength: 10,
                    out fogSystemAddress))
            {
                return false;
            }

            lock (_serverGate)
            {
                _clientFogCacheKey = attachmentGeneration is null ? null : cacheKey;
                _cachedClientFogSystemAddress = attachmentGeneration is null ? 0 : fogSystemAddress;
            }
        }

        // CDOTAFogOfWarSystem context map: slots at +0x60, count at +0x68, capacity at +0x6C, entry stride 0x18, value (CFoW*) at +0x10.
        if (!TryReadPointer(fogSystemAddress + 0x60, out var slots)
            || !_memory.TryRead<int>(fogSystemAddress + 0x68, out var count)
            || !_memory.TryRead<int>(fogSystemAddress + 0x6C, out var capacity)
            || count <= 0
            || capacity is <= 0 or > 64)
        {
            return false;
        }

        ulong cfow = 0;
        for (var i = 0; i < capacity; i++)
        {
            var entryAddr = slots + (ulong)(i * 0x18);
            if (_memory.TryRead<int>(entryAddr + 0x08, out var key)
                && key == 0
                && TryReadPointer(entryAddr + 0x10, out var candidate))
            {
                cfow = candidate;
                break;
            }
        }

        if (!IsUserPointer(cfow)
            || !_memory.TryRead<float>(cfow + (ulong)_offsets.FogMinX, out var minX)
            || !_memory.TryRead<float>(cfow + (ulong)_offsets.FogMinY, out var minY)
            || !_memory.TryRead<float>(cfow + (ulong)_offsets.FogInvCellSize, out var invCellSize)
            || !_memory.TryRead<int>(cfow + (ulong)_offsets.FogGridWidth, out var width)
            || !_memory.TryRead<int>(cfow + (ulong)_offsets.FogGridHeight, out var height)
            || !TryReadPointer(cfow + 0x3E0, out var occlusionGridPtr)
            || !float.IsFinite(minX)
            || !float.IsFinite(minY)
            || !float.IsFinite(invCellSize)
            || invCellSize <= 0f
            || width is <= 0 or > 1024
            || height is <= 0 or > 1024)
        {
            return false;
        }

        var cellCount = width * height;
        if (!_memory.TryReadBytes(occlusionGridPtr, cellCount, out var cells)
            || cells.Length != cellCount)
        {
            return false;
        }

        grid = new ClientFogOcclusionGrid(minX, minY, invCellSize, width, height, cells);
        return true;
    }

    private static bool HasUnobstructedLineOfSight(
        ClientFogOcclusionGrid grid,
        Vector3 viewerOrigin,
        Vector3 targetOrigin)
    {
        var x0 = (int)((viewerOrigin.X - grid.MinX) * grid.InvCellSize);
        var y0 = (int)((viewerOrigin.Y - grid.MinY) * grid.InvCellSize);
        var x1 = (int)((targetOrigin.X - grid.MinX) * grid.InvCellSize);
        var y1 = (int)((targetOrigin.Y - grid.MinY) * grid.InvCellSize);

        if (x0 < 0 || x0 >= grid.Width || y0 < 0 || y0 >= grid.Height
            || x1 < 0 || x1 >= grid.Width || y1 < 0 || y1 >= grid.Height)
        {
            return false;
        }

        var viewerCell = grid.Cells[(y0 * grid.Width) + x0];
        var viewerHeight = viewerCell & 0x1F;
        var targetCell = grid.Cells[(y1 * grid.Width) + x1];
        if ((targetCell & 0x1F) > viewerHeight)
        {
            return false;
        }

        var dx = Math.Abs(x1 - x0);
        var dy = Math.Abs(y1 - y0);
        var sx = x0 < x1 ? 1 : -1;
        var sy = y0 < y1 ? 1 : -1;
        var err = dx - dy;
        var cx = x0;
        var cy = y0;

        while (cx != x1 || cy != y1)
        {
            if (cx != x0 || cy != y0)
            {
                var cell = grid.Cells[(cy * grid.Width) + cx];
                // Low 5 bits (0x1F) are terrain elevation level; high 3 bits (0xE0) are tree / vision blocker flags.
                if ((cell & 0x1F) > viewerHeight || (cell & 0xE0) != 0)
                {
                    return false;
                }
            }

            var e2 = 2 * err;
            if (e2 > -dy)
            {
                err -= dy;
                cx += sx;
            }

            if (e2 < dx)
            {
                err += dx;
                cy += sy;
            }
        }

        return true;
    }

    private bool TryReadAsciiIdentifier(ulong address, out string identifier)
    {
        identifier = string.Empty;
        if (!_memory.TryReadBytes(address, 96, out var bytes) || bytes.Length == 0)
        {
            return false;
        }

        var length = 0;
        while (length < bytes.Length && bytes[length] != 0)
        {
            var b = bytes[length];
            if (b is < 32 or > 126)
            {
                return false;
            }

            length++;
        }

        if (length is 0 or >= 96)
        {
            return false;
        }

        identifier = Encoding.ASCII.GetString(bytes, 0, length);
        return true;
    }

    private bool TryResolveServerEntitySystemGlobal(
        int processId,
        long? attachmentGeneration,
        out ulong serverEntitySystemGlobal)
    {
        serverEntitySystemGlobal = 0;
        if (!_memory.TryGetModule(ServerModuleName, out var serverModule))
        {
            return false;
        }

        var cacheKey = new ServerCacheKey(
            processId,
            attachmentGeneration,
            serverModule.BaseAddress,
            serverModule.Size);
        lock (_serverGate)
        {
            if (attachmentGeneration is not null
                && _serverCacheKey == cacheKey
                && _cachedServerEntitySystemGlobal != 0
                && (_memory as IProcessAttachmentGeneration)?.AttachmentGeneration == attachmentGeneration)
            {
                serverEntitySystemGlobal = _cachedServerEntitySystemGlobal;
                return true;
            }
        }

        if (!ModulePatternScanner.TryResolveRipRelativeAddress(
                _memory,
                serverModule,
                ServerEntitySystemPattern,
                displacementOffset: 3,
                instructionLength: 7,
                out var resolved)
            && !ModulePatternScanner.TryResolveRipRelativeAddress(
                _memory,
                serverModule,
                ServerEntitySystemFallbackPattern,
                displacementOffset: 3,
                instructionLength: 7,
                out resolved))
        {
            return false;
        }

        if (AttachmentChanged(processId, attachmentGeneration))
        {
            return false;
        }

        lock (_serverGate)
        {
            _serverCacheKey = attachmentGeneration is null ? null : cacheKey;
            _cachedServerEntitySystemGlobal = attachmentGeneration is null ? 0 : resolved;
        }

        serverEntitySystemGlobal = resolved;
        return true;
    }

    private bool TryResolveClientParticleManagerGlobal(
        int processId,
        long? attachmentGeneration,
        out ulong particleManagerGlobal)
    {
        particleManagerGlobal = 0;
        if (!_memory.TryGetModule("client.dll", out var clientModule))
        {
            return false;
        }

        var cacheKey = new ClientFogCacheKey(
            processId,
            attachmentGeneration,
            clientModule.BaseAddress,
            clientModule.Size);
        lock (_serverGate)
        {
            if (attachmentGeneration is not null
                && _clientParticleCacheKey == cacheKey
                && _cachedClientParticleManagerGlobal != 0
                && (_memory as IProcessAttachmentGeneration)?.AttachmentGeneration == attachmentGeneration)
            {
                particleManagerGlobal = _cachedClientParticleManagerGlobal;
                return true;
            }
        }

        if (!ModulePatternScanner.TryResolveRipRelativeAddress(
                _memory,
                clientModule,
                ClientParticleManagerPattern,
                displacementOffset: 3,
                instructionLength: 7,
                out var resolved))
        {
            var fallbackCandidate = clientModule.BaseAddress + 0x0640_75B8UL;
            if (!TryReadPointer(fallbackCandidate, out _))
            {
                return false;
            }

            resolved = fallbackCandidate;
        }

        if (AttachmentChanged(processId, attachmentGeneration))
        {
            return false;
        }

        lock (_serverGate)
        {
            _clientParticleCacheKey = attachmentGeneration is null ? null : cacheKey;
            _cachedClientParticleManagerGlobal = attachmentGeneration is null ? 0 : resolved;
        }

        particleManagerGlobal = resolved;
        return true;
    }

    private bool AttachmentChanged(int? processId, long? attachmentGeneration) =>
        !_memory.IsAttached
        || _memory.ProcessId != processId
        || (_memory as IProcessAttachmentGeneration)?.AttachmentGeneration != attachmentGeneration;

    private VisibilitySnapshot AttachmentChangedUnknown() =>
        VisibilitySnapshot.Unknown(
            "Process attachment changed during the visibility sample; discarded mixed-generation data.",
            isAttached: _memory.IsAttached,
            processId: _memory.ProcessId);

    private bool TryReadPointer(ulong address, out ulong pointer) =>
        _memory.TryRead(address, out pointer) && IsUserPointer(pointer);

    private static bool IsUserPointer(ulong pointer) =>
        pointer != 0 && pointer <= 0x0000_7FFF_FFFF_FFFF;

    private static VisibilitySnapshot AttachedUnknown(int? processId, string detail) =>
        VisibilitySnapshot.Unknown(detail, isAttached: true, processId: processId);

    private readonly record struct ServerCacheKey(
        int ProcessId,
        long? AttachmentGeneration,
        ulong ServerBaseAddress,
        int ServerSize);

    private readonly record struct ClientFogCacheKey(
        int ProcessId,
        long? AttachmentGeneration,
        ulong ClientBaseAddress,
        int ClientSize);

    private readonly record struct ClientFogOcclusionGrid(
        float MinX,
        float MinY,
        float InvCellSize,
        int Width,
        int Height,
        byte[] Cells);

    private readonly record struct EntityIdentityEntry(
        int EntityIndex,
        ulong IdentityAddress,
        ulong EntityAddress,
        uint Handle,
        uint Flags);

    private readonly record struct ClientEnemyHeroDescriptor(
        int HeroIndex,
        ulong HeroAddress,
        string HeroName,
        bool IsDormant,
        bool HasValidSceneOrigin,
        Vector3 SceneOrigin);

    private bool TryReadWardType(ulong entityAddress, out bool isSentry)
    {
        isSentry = false;
        if (!TryReadPointer(entityAddress + (ulong)_offsets.EntityInstanceIdentity, out var identity))
        {
            return false;
        }

        foreach (var stringOffset in new ulong[] { 0x20, 0x18, 0x28 })
        {
            if (TryReadPointer(identity + stringOffset, out var namePtr)
                && TryReadAsciiIdentifier(namePtr, out var rawName))
            {
                if (string.Equals(rawName, "npc_dota_observer_wards", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(rawName, "npc_dota_ward_base", StringComparison.OrdinalIgnoreCase))
                {
                    isSentry = false;
                    return true;
                }

                if (string.Equals(rawName, "npc_dota_sentry_wards", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(rawName, "npc_dota_ward_base_truesight", StringComparison.OrdinalIgnoreCase))
                {
                    isSentry = true;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsPlacedWardParticle(string vpcfPath, out bool isSentry)
    {
        isSentry = false;
        if (vpcfPath.Contains("healing_ward", StringComparison.OrdinalIgnoreCase)
            || vpcfPath.Contains("plague_ward", StringComparison.OrdinalIgnoreCase)
            || vpcfPath.Contains("death_ward", StringComparison.OrdinalIgnoreCase)
            || vpcfPath.Contains("nether_ward", StringComparison.OrdinalIgnoreCase)
            || vpcfPath.Contains("serpent_ward", StringComparison.OrdinalIgnoreCase)
            || vpcfPath.Contains("arc_warden", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (vpcfPath.Contains("/wards/", StringComparison.OrdinalIgnoreCase)
            || vpcfPath.Contains("ward_spawn_generic", StringComparison.OrdinalIgnoreCase)
            || vpcfPath.Contains("ward_observer", StringComparison.OrdinalIgnoreCase)
            || vpcfPath.Contains("ward_sentry", StringComparison.OrdinalIgnoreCase)
            || vpcfPath.Contains("ward_true_sight", StringComparison.OrdinalIgnoreCase)
            || vpcfPath.EndsWith("/ward.vpcf", StringComparison.OrdinalIgnoreCase))
        {
            isSentry = vpcfPath.Contains("sentry", StringComparison.OrdinalIgnoreCase)
                || vpcfPath.Contains("true_sight", StringComparison.OrdinalIgnoreCase);
            return true;
        }

        return false;
    }

    private readonly record struct ActiveTeleportEntry(
        EnemyHeroTeleportMarker Marker,
        int HeroIndex,
        DateTimeOffset FirstSeenUtc,
        DateTimeOffset LastSeenUtc);

    private readonly record struct CachedWardEntry(
        EnemyWardMarker Marker,
        DateTimeOffset FirstSeenUtc,
        DateTimeOffset LastSeenUtc);
}
