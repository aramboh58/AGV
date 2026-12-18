using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using AGV.Core.Enums;
using AGV.Core.Interfaces;
using AGV.Core.Logging;
using AGV.Core.Messages;
using AGV.Fleet.Infrastructure;
using AGV.Topology.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AGV.Fleet.Services
{
    /// <summary>
    /// Implements ITrafficManager — the five-phase traffic control cycle.
    ///
    /// Five-phase cycle (per itinerary move, to-node centric):
    ///   Phase 1 — CHECK + LOCK (atomic):
    ///     All check table checks must pass before ANY lock acquired.
    ///     Highest priority waiter wins on contention clearance.
    ///   Phase 2 — DETOUR:
    ///     Evaluated before locking past detour boundary.
    ///   Phase 3 — COMMAND:
    ///     Locked window sent to vehicle via MQTT order burst.
    ///   Phase 4 — UNLOCK:
    ///     From-node released when vehicle reports to-node arrival.
    ///
    /// Lock scope (three resource types):
    ///   Nodes (primary)
    ///   Moves/edges (implicit with node lock)
    ///   Explicit lateral moves + cascading endpoint nodes
    ///
    /// Critical invariant:
    ///   On ANY vehicle fault, ReleaseAllLocksAsync is called FIRST
    ///   before any other transfer or recovery logic runs.
    ///   Orphaned locks silently block traffic indefinitely.
    ///
    /// Deadlock detection:
    ///   One-tick ghost filter — defer one tick before confirming.
    ///   Escape node detour of lowest-cost vehicle to resolve.
    /// </summary>
    public sealed class TrafficManagerService
        : BackgroundService, ITrafficManager
    {
        private readonly RuntimeBlockingState _blockingState;
        private readonly CheckTableCache _checkTable;
        private readonly VehicleRegistry _registry;
        private readonly ChannelRegistry _channels;
        private readonly ICustomizationApi _customization;
        private readonly RoadMapGraphHolder _graphHolder;
        private readonly ILogger _logger;
        private readonly ILogger _lockLogger;
        private readonly ILogger _deadlockLogger;

        // Deadlock detection state
        // Key: (waitingVehicleId, wantedNodeId)
        // Value: tick count this contention has been observed
        private readonly Dictionary<(int, int), int>
            _contentionTicks = new();

        // Ghost filter threshold — confirm deadlock after N ticks
        private const int DeadlockConfirmTicks = 1;

        // A deadlock that persists is re-submitted for resolution this often
        private static readonly TimeSpan DeadlockRetryInterval =
            TimeSpan.FromSeconds(5);

        // Cycles already reported: signature (sorted vehicle ids) → last
        // request time. Touched only by the deadlock evaluation loop.
        private readonly Dictionary<string, DateTime>
            _reportedDeadlocks = new();

        // Vehicle itinerary tracking
        // Key: vehicleId, Value: ordered list of planned node IDs
        private readonly Dictionary<int, List<int>>
            _vehicleItineraries = new();

        // Area transit event callbacks
        private Func<AreaTransitEvent, CancellationToken, Task>?
            _onAreaEntered;
        private Func<AreaTransitEvent, CancellationToken, Task>?
            _onAreaExited;

        private readonly object _trafficLock = new();

        // Check-induced waits: vehicle -> vehicle holding the guarded node
        // or move that made its check fail. Lets deadlock detection see
        // cycles that run through checks, not just through node locks.
        // Guarded by _trafficLock.
        private readonly Dictionary<int, (int Holder, int Guarded, bool IsMove, bool IsDistance, bool IsItinerary)> _checkWaits = new();

        // Check-only deadlock yield. A cycle that persists (and that the
        // fleet manager cannot re-route around) is broken by letting one
        // check-blocked vehicle past its check once. Node/move locks stay
        // strict, so vehicles still cannot occupy the same node.
        // Both guarded by _trafficLock.
        private readonly Dictionary<int, DateTime> _checkBypass = new();
        private readonly Dictionary<string, (DateTime First, DateTime Last)> _cycleSeen = new();
        private static readonly TimeSpan CheckYieldAfter = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan CheckBypassLife = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan CycleMemory = TimeSpan.FromSeconds(5);

        public TrafficManagerService(
            RuntimeBlockingState blockingState,
            CheckTableCache checkTable,
            VehicleRegistry registry,
            ChannelRegistry channels,
            ICustomizationApi customization,
            RoadMapGraphHolder graphHolder,
            ILoggerFactory loggerFactory,
            IConfiguration? configuration = null)
        {
            _graphHolder = graphHolder;
            _blockingState = blockingState;
            _checkTable = checkTable;
            _registry = registry;
            _channels = channels;
            _customization = customization;
            _logger = loggerFactory.CreateLogger(LogDomains.Traffic);
            _lockLogger = loggerFactory.CreateLogger(LogDomains.LockManager);
            _deadlockLogger = loggerFactory.CreateLogger(LogDomains.Deadlock);

            // Check yield (breaks a persistent check-only deadlock by letting
            // one vehicle past its check). Off unless Traffic:CheckYieldEnabled
            // is true: it can put vehicles head-on in a lane.
            _checkYieldEnabled = bool.TryParse(
                configuration?["Traffic:CheckYieldEnabled"], out var y) && y;
            _logger.LogInformation(
                "Traffic: check yield {State}", _checkYieldEnabled ? "ENABLED" : "disabled");
            if (int.TryParse(configuration?["Traffic:MoveCheckKeyMultiplier"], out var mk) && mk > 0)
                _moveKeyMultiplier = mk;
            LoadAreas(configuration);
        }

        private readonly bool _checkYieldEnabled;
        private readonly int _moveKeyMultiplier = 10000;

        // ----------------------------------------------------------------
        // Area capacity (implicit area checks, as in the FMC/JBT systems).
        // An area is a node set with a vehicle capacity. A move from outside
        // the area into it is held while the area is full. Moves inside the
        // area and exits are never checked, so a full area can always drain.
        // Entries from a DestinationOnly node (a vehicle coming back out of
        // a storage lane) are exempt for the same reason.
        // Config (Traffic:Zones, array; Traffic:Areas accepted as an older name):
        // Name, Nodes ("2757-2763,7473"), optional Capacity (absent or 0 = no
        // limit, so a zone can carry policies only), optional Policies.
        // Neither section present = no zones.
        // ----------------------------------------------------------------
        private sealed record AreaDef(string Name, int Capacity, HashSet<int> Nodes,
                                      HashSet<string> Policies);
        // Named per-area policies (Traffic:Areas[].Policies, comma separated).
        // Each is an explicit, logged, switchable layer; none is on by default.
        //   WaiveGuardsOfEntryWaiters (old name WaiveGuardsForInside) - a vehicle
        //     held at this zone's capacity entry does not
        //     guard moves of vehicles already inside it. Only safe where a node
        //     lock covers the whole vehicle footprint (a lock-protected footprint).
        private const string PolicyWaiveGuardsForInside = "WaiveGuardsOfEntryWaiters";
        private const string PolicyWaiveGuardsForInsideOld = "WaiveGuardsForInside";
        private readonly List<AreaDef> _areas = new();
        // Granted entry not yet visible as a node lock: (vehicle, area index) -> expiry.
        // Guarded by _trafficLock.
        private readonly Dictionary<(int Vehicle, int Area), DateTime> _areaReserved = new();
        private readonly HashSet<(int Vehicle, int Area)> _areaHoldLogged = new();
        private static readonly TimeSpan AreaReserveLife = TimeSpan.FromSeconds(20);

        // Vehicles currently held at an area entry: vehicle -> (area, last retry).
        // A vehicle waiting outside a full area must never block one already
        // inside it (11/25: V8 held at 3559 by the area check was the guard
        // node for V4 at 7473 inside the area, whose exit would have freed it).
        // Guarded by _trafficLock.
        private readonly Dictionary<int, (int Area, DateTime Last)> _areaWaiting = new();
        private static readonly TimeSpan AreaWaitFresh = TimeSpan.FromSeconds(6);

        /// <summary>True when 'holder' is held at the entry of an area that
        /// 'requester' is already inside: the holder's node must not guard
        /// the requester's move.</summary>
        private bool GuardWaivedByAreaWait(int requester, int holder, int ownerNodeId)
        {
            if (_areas.Count == 0) return false;
            lock (_trafficLock)
            {
                if (!_areaWaiting.TryGetValue(holder, out var w)) return false;
                if (!_areas[w.Area].Policies.Contains(PolicyWaiveGuardsForInside)) return false;
                var now = DateTime.UtcNow;
                if (now - w.Last > AreaWaitFresh) { _areaWaiting.Remove(holder); return false; }
                // "Inside" = holds a zone node, or is a lane return: a vehicle
                // leaving a storage lane head (DestinationOnly) into the zone is
                // exempt from the capacity limit, so it must not be blocked by
                // an entry waiter either (12/2: V5 leaving lane 7470 was held by
                // V1 waiting at 3559, which froze V6/V10/V8/V4 inside).
                var waived = AreaOccupantsLocked(w.Area, now).Contains(requester)
                    || (_areas[w.Area].Nodes.Contains(ownerNodeId)
                        && _registry.GetById(requester)?.CurrentNodeId is int cn
                        && _graphHolder.Graph?.IsDestinationOnly(cn) == true);
                if (waived)
                    _lockLogger.LogDebug(
                        "Guard waived: V{Holder} is held at the entry of '{Area}', V{Req} is inside",
                        holder, _areas[w.Area].Name, requester);
                return waived;
            }
        }

        private static HashSet<int> ParseNodeList(string? text)
        {
            var set = new HashSet<int>();
            foreach (var part in (text ?? "").Split(
                new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var p = part.Trim();
                var dash = p.IndexOf('-', 1 > p.Length ? 0 : 1);
                if (dash > 0 && int.TryParse(p[..dash], out var a)
                    && int.TryParse(p[(dash + 1)..], out var b) && b >= a)
                {
                    for (var n = a; n <= b; n++) set.Add(n);
                }
                else if (int.TryParse(p, out var one)) set.Add(one);
            }
            return set;
        }

        private void LoadAreas(IConfiguration? configuration)
        {
            var section = configuration?.GetSection("Traffic:Zones");
            if (section is null || !section.Exists())
                section = configuration?.GetSection("Traffic:Areas");
            var children = section?.GetChildren().ToList();
            if (children is { Count: > 0 })
            {
                foreach (var c in children)
                {
                    var nodes = ParseNodeList(c["Nodes"]);
                    var cap = 0; // 0 = no capacity limit
                    if (!string.IsNullOrWhiteSpace(c["Capacity"])
                        && (!int.TryParse(c["Capacity"], out cap) || cap < 0))
                        cap = -1;
                    if (nodes.Count == 0 || cap < 0)
                    {
                        _logger.LogWarning(
                            "Traffic zone '{Name}' ignored: needs Nodes and a Capacity >= 0", c["Name"]);
                        continue;
                    }
                    var pol = new HashSet<string>(
                        (c["Policies"] ?? "").Split(new[] { ',', ';', ' ' },
                            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                        StringComparer.OrdinalIgnoreCase);
                    if (pol.Remove(PolicyWaiveGuardsForInsideOld))
                        pol.Add(PolicyWaiveGuardsForInside);
                    _areas.Add(new AreaDef(c["Name"] ?? $"Zone{_areas.Count + 1}", cap, nodes, pol));
                }
            }

            foreach (var a in _areas)
                _logger.LogInformation(
                    "Traffic zone '{Name}': capacity {Cap}, {Count} nodes, policies: {Policies}",
                    a.Name, a.Capacity == 0 ? "unlimited" : a.Capacity.ToString(), a.Nodes.Count,
                    a.Policies.Count == 0 ? "none" : string.Join(",", a.Policies));
        }

        /// <summary>Vehicles in area i: node-lock holders plus unexpired entry
        /// reservations. Caller holds _trafficLock.</summary>
        private HashSet<int> AreaOccupantsLocked(int i, DateTime now)
        {
            var occ = new HashSet<int>();
            foreach (var n in _areas[i].Nodes)
                if (_blockingState.GetNodeBlock(n) is { IsVehicleLock: true } b
                    && b.LockedByVehicleId is int h)
                    occ.Add(h);

            foreach (var kv in _areaReserved.Where(k => k.Key.Area == i).ToList())
            {
                if (kv.Value <= now || occ.Contains(kv.Key.Vehicle))
                    _areaReserved.Remove(kv.Key);
                else
                    occ.Add(kv.Key.Vehicle);
            }
            return occ;
        }

        private TrafficClearance EvaluateAreaEntry(int vehicleId, int fromNodeId, int toNodeId)
        {
            if (_areas.Count == 0) return TrafficClearance.Granted;
            if (_graphHolder.Graph?.IsDestinationOnly(fromNodeId) == true)
                return TrafficClearance.Granted;

            for (var i = 0; i < _areas.Count; i++)
            {
                var area = _areas[i];
                if (area.Capacity <= 0) continue; // policy-only zone
                if (!area.Nodes.Contains(toNodeId) || area.Nodes.Contains(fromNodeId))
                    continue;

                string? holdLog = null;
                lock (_trafficLock)
                {
                    var now = DateTime.UtcNow;
                    var occ = AreaOccupantsLocked(i, now);
                    if (occ.Contains(vehicleId))
                    {
                        _areaReserved[(vehicleId, i)] = now + AreaReserveLife;
                        _areaWaiting.Remove(vehicleId);
                        continue;
                    }
                    if (occ.Count >= area.Capacity)
                    {
                        _areaWaiting[vehicleId] = (i, now);
                        if (_areaHoldLogged.Add((vehicleId, i)))
                            holdLog = $"AREA FULL: vehicle {vehicleId} held at node {fromNodeId} " +
                                      $"before entering '{area.Name}' via node {toNodeId} " +
                                      $"(occupancy {occ.Count}/{area.Capacity}: " +
                                      $"{string.Join(",", occ.OrderBy(v => v).Select(v => "V" + v))})";
                        else
                            _lockLogger.LogDebug(
                                "Area check '{Area}': vehicle {V} held, occupancy {Occ}/{Cap}",
                                area.Name, vehicleId, occ.Count, area.Capacity);
                    }
                    else
                    {
                        _areaReserved[(vehicleId, i)] = now + AreaReserveLife;
                        _areaWaiting.Remove(vehicleId);
                        if (_areaHoldLogged.Remove((vehicleId, i)))
                            holdLog = $"AREA ENTRY: vehicle {vehicleId} enters '{area.Name}' via node " +
                                      $"{toNodeId} after waiting (occupancy now {occ.Count + 1}/{area.Capacity})";
                        else
                            _lockLogger.LogDebug(
                                "Area check '{Area}': vehicle {V} enters, occupancy {Occ}/{Cap}",
                                area.Name, vehicleId, occ.Count + 1, area.Capacity);
                        continue;
                    }
                }
                if (holdLog is not null) _logger.LogInformation("{Msg}", holdLog);
                return TrafficClearance.Hold;
            }
            return TrafficClearance.Granted;
        }

        // ----------------------------------------------------------------
        // BackgroundService
        // ----------------------------------------------------------------

        protected override async Task ExecuteAsync(
            CancellationToken stoppingToken)
        {
            _logger.LogInformation("TrafficManagerService starting");

            // Process deadlock detection on a timer
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500),
                    stoppingToken);
                if (stoppingToken.IsCancellationRequested) break;

                EvaluateDeadlocks(stoppingToken);
            }

            _logger.LogInformation("TrafficManagerService stopped");
        }

        // ----------------------------------------------------------------
        // ITrafficManager — Phase 1: CHECK + LOCK
        // ----------------------------------------------------------------

        public async Task<TrafficClearance> RequestClearanceAsync(
            int vehicleId,
            int fromNodeId,
            int toNodeId,
            int moveId,
            CancellationToken cancellationToken = default)
        {
            // Check for permanent engineer blocks first
            if (_blockingState.IsNodeBlocked(toNodeId))
            {
                var block = _blockingState.GetNodeBlock(toNodeId);
                if (block is not null && !block.IsVehicleLock)
                {
                    _lockLogger.LogWarning(
                        "Node {NodeId} permanently blocked " +
                        "(reason={Reason}) — denying vehicle {VehicleId}",
                        toNodeId, block.Reason, vehicleId);
                    return TrafficClearance.Denied;
                }

                // Vehicle lock — another vehicle holds this node
                RecordContention(vehicleId, toNodeId);
                _lockLogger.LogDebug(
                    "Vehicle {VehicleId} waiting for node {NodeId} " +
                    "(held by vehicle {Holder})",
                    vehicleId, toNodeId,
                    _blockingState.GetNodeBlock(toNodeId)?.LockedByVehicleId);
                return TrafficClearance.Hold;
            }

            if (_blockingState.IsMoveBlocked(moveId))
            {
                var block = _blockingState.GetMoveBlock(moveId);
                if (block is not null && !block.IsVehicleLock)
                    return TrafficClearance.Denied;
                return TrafficClearance.Hold;
            }

            // Run check table checks
            var clearance = await RunCheckTableAsync(
                vehicleId, fromNodeId, toNodeId, moveId,
                cancellationToken);

            if (clearance == TrafficClearance.Granted)
            {
                // Clear any contention record for this vehicle/node
                ClearContention(vehicleId, toNodeId);
                lock (_trafficLock) _checkWaits.Remove(vehicleId);
            }
            else if (clearance == TrafficClearance.Hold)
            {
                RecordContention(vehicleId, toNodeId);
            }

            return clearance;
        }

        // ----------------------------------------------------------------
        // ITrafficManager — Lock acquisition
        // ----------------------------------------------------------------

        public Task AcquireLocksAsync(
            int vehicleId,
            int nodeId,
            int moveId,
            CancellationToken cancellationToken = default)
        {
            var vehicle = _registry.GetById(vehicleId);
            var reason = BlockReason.Unknown;

            _blockingState.BlockNode(nodeId, new NodeBlockRecord
            {
                LockedByVehicleId = vehicleId,
                Reason = reason,
            });

            _blockingState.BlockMove(moveId, new MoveBlockRecord
            {
                LockedByVehicleId = vehicleId,
                Reason = reason,
            });

            _lockLogger.LogDebug(
                "Vehicle {VehicleId} acquired lock on " +
                "node {NodeId} / move {MoveId}",
                vehicleId, nodeId, moveId);

            return Task.CompletedTask;
        }

        public Task HoldNodeAsync(
            int vehicleId,
            int nodeId,
            CancellationToken cancellationToken = default)
        {
            _blockingState.BlockNode(nodeId, new NodeBlockRecord
            {
                LockedByVehicleId = vehicleId,
                Reason = BlockReason.Unknown,
            });

            _lockLogger.LogDebug(
                "Vehicle {VehicleId} holds node {NodeId}",
                vehicleId, nodeId);

            return Task.CompletedTask;
        }

        // ----------------------------------------------------------------
        // ITrafficManager — Lock release (Phase 4: UNLOCK)
        // ----------------------------------------------------------------

        public Task ReleaseLocksAsync(
            int vehicleId,
            int nodeId,
            int moveId,
            CancellationToken cancellationToken = default)
        {
            // Only the holder may release: a stale release must never
            // free a resource another vehicle (or an engineer block)
            // now holds.
            if (_blockingState.GetNodeBlock(nodeId)?.LockedByVehicleId
                == vehicleId)
                _blockingState.UnblockNode(nodeId);
            if (_blockingState.GetMoveBlock(moveId)?.LockedByVehicleId
                == vehicleId)
                _blockingState.UnblockMove(moveId);

            _lockLogger.LogDebug(
                "Vehicle {VehicleId} released lock on " +
                "node {NodeId} / move {MoveId}",
                vehicleId, nodeId, moveId);

            return Task.CompletedTask;
        }

        // ----------------------------------------------------------------
        // ITrafficManager — Orphaned lock release (CRITICAL on fault)
        // ----------------------------------------------------------------

        public Task ReleaseAllLocksAsync(
            int vehicleId,
            CancellationToken cancellationToken = default)
        {
            var releasedNodes = _blockingState
                .ReleaseAllVehicleLocks(vehicleId);
            var releasedMoves = _blockingState
                .ReleaseAllVehicleMoveLocks(vehicleId);

            // Clear any contention records for this vehicle
            lock (_trafficLock)
            {
                var keys = _contentionTicks.Keys
                    .Where(k => k.Item1 == vehicleId)
                    .ToList();
                foreach (var key in keys)
                    _contentionTicks.Remove(key);

                _vehicleItineraries.Remove(vehicleId);
                _checkWaits.Remove(vehicleId);
                foreach (var k in _areaReserved.Keys
                    .Where(k => k.Vehicle == vehicleId).ToList())
                    _areaReserved.Remove(k);
                _areaHoldLogged.RemoveWhere(k => k.Vehicle == vehicleId);
                _areaWaiting.Remove(vehicleId);
            }

            _logger.LogInformation(
                "Vehicle {VehicleId} fault: released {NodeCount} node " +
                "locks and {MoveCount} move locks",
                vehicleId,
                releasedNodes.Count,
                releasedMoves.Count);

            // Signal routing engine to rebuild with updated blocking state
            _ = _channels.RoutingRebuildRequests.Writer
                .TryWrite(true);

            return Task.CompletedTask;
        }

        // ----------------------------------------------------------------
        // ITrafficManager — State queries
        // ----------------------------------------------------------------

        public IReadOnlySet<int> GetLockedNodeIds()
            => _blockingState.GetBlockedNodeIds();

        public IReadOnlySet<int> GetLockedMoveIds()
            => _blockingState.GetBlockedMoveIds();

        public IReadOnlySet<int> GetVehicleLockedNodeIds(int vehicleId)
            => _blockingState.GetVehicleLockedNodeIds(vehicleId);

        public IReadOnlySet<int> GetVehicleLockedMoveIds(int vehicleId)
            => _blockingState.GetVehicleLockedMoveIds(vehicleId);

        public void ClearContentions(int vehicleId)
        {
            lock (_trafficLock)
            {
                foreach (var key in _contentionTicks.Keys
                    .Where(k => k.Item1 == vehicleId).ToList())
                    _contentionTicks.Remove(key);
                _checkWaits.Remove(vehicleId);
            }
        }

        /// <summary>
        /// The vehicle currently holding the lock on a node, or null if
        /// the node is unlocked or blocked by an engineer block.
        /// </summary>
        public int? GetNodeHolderVehicleId(int nodeId)
            => _blockingState.GetNodeBlock(nodeId)?.LockedByVehicleId;

        /// <summary>
        /// Nodes this vehicle is currently waiting on (contention
        /// recorded and not yet granted). Used by the dashboard popup.
        /// </summary>
        public IReadOnlyList<int> GetVehicleWaitedNodeIds(int vehicleId)
        {
            lock (_trafficLock)
            {
                return _contentionTicks.Keys
                    .Where(k => k.Item1 == vehicleId)
                    .Select(k => k.Item2)
                    .ToList()
                    .AsReadOnly();
            }
        }

        // ----------------------------------------------------------------
        // ITrafficManager — Area occupancy
        // ----------------------------------------------------------------

        public async Task UpdateAreaOccupancyAsync(
            int vehicleId,
            int nodeId,
            OccupancyUpdateType updateType,
            CancellationToken cancellationToken = default)
        {
            // Area updates happen via the road map's node-area membership
            // For now log the transition — full implementation in next phase
            _logger.LogDebug(
                "Vehicle {VehicleId} {UpdateType} node {NodeId}",
                vehicleId, updateType, nodeId);

            await Task.CompletedTask;
        }

        public int GetAreaOccupancy(int areaId)
            => _blockingState.GetAreaOccupancy(areaId);

        public void OnAreaEntered(
            Func<AreaTransitEvent, CancellationToken, Task> handler)
            => _onAreaEntered = handler;

        public void OnAreaExited(
            Func<AreaTransitEvent, CancellationToken, Task> handler)
            => _onAreaExited = handler;

        // ----------------------------------------------------------------
        // Truncate-and-append (redirect + detour)
        // ----------------------------------------------------------------

        /// <summary>
        /// Truncates a vehicle's planned itinerary at the commanded-to
        /// node and appends a new path. Used for both redirects and
        /// detours — single unified mechanism.
        ///
        /// Truncation point is the commanded-to node (NOT the locked-to
        /// node). All locks beyond the commanded-to node are released.
        /// </summary>
        public async Task TruncateAndAppendAsync(
            int vehicleId,
            int truncationNodeId,
            IReadOnlyList<int> newItinerary,
            string reason,
            CancellationToken cancellationToken = default)
        {
            // Release all locks beyond truncation point
            var lockedNodes = _blockingState
                .GetVehicleLockedNodeIds(vehicleId);

            // 9/20 diagnostic session: released-node logging moved
            // outside the lock (was inside a loop inside the lock —
            // worse than a single call, since it could fire multiple
            // times per lock acquisition). See MissionQueueService.cs
            // for the full rationale — a stuck/slow log write of any
            // kind can no longer hold this application lock hostage.
            var releasedNodeIds = new List<int>();

            lock (_trafficLock)
            {
                if (_vehicleItineraries.TryGetValue(vehicleId,
                    out var itinerary))
                {
                    // Find truncation point in current itinerary
                    var truncIdx = itinerary.IndexOf(truncationNodeId);
                    if (truncIdx >= 0)
                    {
                        // Release locks for nodes beyond truncation
                        for (int i = truncIdx + 1; i < itinerary.Count; i++)
                        {
                            var nodeId = itinerary[i];
                            if (lockedNodes.Contains(nodeId))
                            {
                                _blockingState.UnblockNode(nodeId);
                                releasedNodeIds.Add(nodeId);
                            }
                        }
                    }

                    // Replace itinerary from truncation point
                    var newFull = itinerary
                        .Take(truncIdx + 1)
                        .Concat(newItinerary)
                        .ToList();
                    _vehicleItineraries[vehicleId] = newFull;
                }
            }

            foreach (var nodeId in releasedNodeIds)
            {
                _lockLogger.LogDebug(
                    "TruncateAndAppend: released " +
                    "node {NodeId} for vehicle {VehicleId}",
                    nodeId, vehicleId);
            }

            _logger.LogInformation(
                "TruncateAndAppend: vehicle {VehicleId} " +
                "truncated at node {TruncationNode} " +
                "(reason={Reason}, new path length={Length})",
                vehicleId, truncationNodeId,
                reason, newItinerary.Count);

            // Signal routing rebuild
            await _channels.RoutingRebuildRequests.Writer
                .WriteAsync(true, cancellationToken);
        }

        public IReadOnlyList<int> GetBlockedVehicleIds()
        {
            lock (_trafficLock)
            {
                return _contentionTicks.Keys
                    .Select(k => k.Item1)
                    .Distinct()
                    .ToList()
                    .AsReadOnly();
            }
        }

        // ----------------------------------------------------------------
        // Deadlock detection
        // ----------------------------------------------------------------

        private void EvaluateDeadlocks(CancellationToken cancellationToken)
        {
            List<(int waitingVehicle, int wantedNode, int ticks)>
                sustained;

            lock (_trafficLock)
            {
                // Increment tick counters for all current contentions
                var keys = _contentionTicks.Keys.ToList();
                foreach (var key in keys)
                    _contentionTicks[key]++;

                // Find contentions that have persisted beyond ghost threshold
                sustained = _contentionTicks
                    .Where(kvp => kvp.Value > DeadlockConfirmTicks)
                    .Select(kvp => (kvp.Key.Item1, kvp.Key.Item2,
                                    kvp.Value))
                    .ToList();
            }

            var cycles = sustained.Count >= 2
                ? DetectCircularDependencies(sustained)
                : new List<List<int>>();

            var now = DateTime.UtcNow;
            var current = new HashSet<string>();

            lock (_trafficLock)
            {
                foreach (var k in _cycleSeen
                    .Where(kv => now - kv.Value.Last > CycleMemory)
                    .Select(kv => kv.Key).ToList())
                    _cycleSeen.Remove(k);
            }

            foreach (var cycle in cycles)
            {
                var signature = string.Join(",", cycle.OrderBy(v => v));
                current.Add(signature);

                // How long this cycle has been around (it can flap because
                // a re-route restarts the contention ticks).
                bool newlySeen;
                TimeSpan age;
                lock (_trafficLock)
                {
                    if (_cycleSeen.TryGetValue(signature, out var cs))
                    {
                        newlySeen = false;
                        age = now - cs.First;
                        _cycleSeen[signature] = (cs.First, now);
                    }
                    else
                    {
                        newlySeen = true;
                        age = TimeSpan.Zero;
                        _cycleSeen[signature] = (now, now);
                    }
                }
                if (newlySeen)
                    _deadlockLogger.LogWarning(
                        "Deadlock detail: {Detail}",
                        string.Join("; ", cycle.Select(v => DescribeWait(v, sustained))));
                if (age >= CheckYieldAfter)
                    TryYieldByCheckBypass(cycle, sustained, age);

                var chain = string.Join(" → ", cycle.Select(v => $"V{v}"));

                if (!_reportedDeadlocks.TryGetValue(signature, out var last))
                {
                    // First sighting: report once
                    _deadlockLogger.LogError(
                        "DEADLOCK CONFIRMED: {VehicleCount} vehicles " +
                        "in circular lock dependency: {Chain}",
                        cycle.Count, chain);

                    _ = _channels.ForensicFlushRequests.Writer.TryWrite(
                        new ForensicFlushRequest
                        {
                            TriggerEvent = "DeadlockConfirmed",
                            PrimaryVehicleId = cycle[0],
                            InvolvedVehicleIds = cycle,
                        });

                    _ = _channels.Alerts.Writer.TryWrite(
                        new AlertUpdate(
                            AlertType.Deadlock,
                            cycle[0],
                            $"Deadlock detected: {chain}",
                            now));

                    _reportedDeadlocks[signature] = now;
                    DeadlockMetrics.RecordDetected();
                    RequestResolution(cycle);
                }
                else if (now - last >= DeadlockRetryInterval)
                {
                    // Still deadlocked: ask again (quietly)
                    _deadlockLogger.LogWarning(
                        "Deadlock persists: {Chain} — retrying resolution",
                        chain);
                    _reportedDeadlocks[signature] = now;
                    RequestResolution(cycle);
                }
            }

            // Forget cycles that no longer exist
            foreach (var signature in _reportedDeadlocks.Keys
                .Where(k => !current.Contains(k)).ToList())
            {
                _reportedDeadlocks.Remove(signature);
                _deadlockLogger.LogInformation(
                    "Deadlock cleared: vehicles {Vehicles}", signature);
            }
        }

        /// <summary>
        /// Finds every circular wait. Each vehicle waits on at most one
        /// holder, so the wait-for graph has out-degree 1 and a cycle is
        /// found by following the chain until a vehicle repeats. Only the
        /// vehicles in the cycle are returned, not those queued behind it.
        /// </summary>
        private List<List<int>> DetectCircularDependencies(
            List<(int waiting, int wanted, int ticks)> contentions)
        {
            // Wait-for graph: vehicleA waits for a node held by vehicleB
            var waitFor = new Dictionary<int, int>();

            foreach (var (waiting, wanted, _) in contentions)
            {
                var block = _blockingState.GetNodeBlock(wanted);
                if (block?.LockedByVehicleId is int holder
                    && holder != waiting)
                {
                    waitFor[waiting] = holder;
                }
                else
                {
                    // Not waiting on a node lock: waiting on a check?
                    lock (_trafficLock)
                    {
                        if (_checkWaits.TryGetValue(waiting, out var cw)
                            && cw.Holder != waiting)
                            waitFor[waiting] = cw.Holder;
                    }
                }
            }

            var cycles = new List<List<int>>();
            var done = new HashSet<int>();

            foreach (var start in waitFor.Keys)
            {
                if (done.Contains(start)) continue;

                var path = new List<int>();
                var position = new Dictionary<int, int>();
                var current = start;

                while (!done.Contains(current))
                {
                    if (position.TryGetValue(current, out var at))
                    {
                        cycles.Add(path.GetRange(at, path.Count - at));
                        break;
                    }

                    position[current] = path.Count;
                    path.Add(current);

                    if (!waitFor.TryGetValue(current, out var next)) break;
                    current = next;
                }

                foreach (var v in path) done.Add(v);
            }

            return cycles;
        }

        private string DescribeWait(
            int v, List<(int waitingVehicle, int wantedNode, int ticks)> sustained)
        {
            var wanted = sustained.Where(s => s.waitingVehicle == v)
                .Select(s => s.wantedNode).FirstOrDefault();
            var nb = wanted > 0 ? _blockingState.GetNodeBlock(wanted) : null;
            if (nb?.LockedByVehicleId is int h && h != v)
                return $"V{v} waits for node {wanted} held by V{h}";
            lock (_trafficLock)
            {
                if (_checkWaits.TryGetValue(v, out var cw))
                    return $"V{v} held entering node {wanted} by " +
                           $"{(cw.IsItinerary ? "Itinerary" : cw.IsDistance ? "Distance" : cw.IsMove ? "Move" : "Node")} check " +
                           $"(guard {(cw.IsMove ? "move" : "node")} {cw.Guarded} held by V{cw.Holder})";
            }
            return $"V{v} waits (reason unknown)";
        }

        /// <summary>
        /// A cycle that has persisted for CheckYieldAfter and contains
        /// vehicles blocked by a check (not a node lock) is broken by
        /// letting one of them past its checks once. Order: Itinerary /
        /// NodeWithItinerary first, then Node/Move, Distance last; lowest
        /// vehicle id first. One yield at a time per cycle.
        /// </summary>
        private void TryYieldByCheckBypass(
            List<int> cycle,
            List<(int waitingVehicle, int wantedNode, int ticks)> sustained,
            TimeSpan age)
        {
            if (!_checkYieldEnabled) return;
            int victim;
            (int Holder, int Guarded, bool IsMove, bool IsDistance, bool IsItinerary) cw;
            lock (_trafficLock)
            {
                var now = DateTime.UtcNow;
                if (cycle.Any(v => _checkBypass.TryGetValue(v, out var e) && e > now))
                    return;

                var candidates = new List<int>();
                foreach (var v in cycle)
                {
                    if (!_checkWaits.TryGetValue(v, out var cwv)) continue;
                    // Never yield a Distance check: it is the lane-occupancy guard
                    // (11/21: yielding it put two vehicles head-on in a lane).
                    if (cwv.IsDistance) continue;
                    // blocked by a node lock held by another vehicle? then not a check wait
                    var nodeLocked = sustained.Any(s =>
                        s.waitingVehicle == v
                        && _blockingState.GetNodeBlock(s.wantedNode)?.LockedByVehicleId
                            is int h && h != v);
                    if (!nodeLocked) candidates.Add(v);
                }
                if (candidates.Count == 0) return;

                // Merge-arbitration (Itinerary) checks first: node locks still
                // arbitrate physically. Node/Move next. Distance last: it is the
                // lane-occupancy / following-distance guard (yielding it put two
                // vehicles head-on in a lane on 11/21).
                static int Rank((int Holder, int Guarded, bool IsMove,
                                bool IsDistance, bool IsItinerary) w)
                    => w.IsItinerary ? 0 : w.IsDistance ? 2 : 1;
                victim = candidates
                    .OrderBy(v => Rank(_checkWaits[v]))
                    .ThenBy(v => v).First();
                cw = _checkWaits[victim];
                _checkBypass[victim] = now + CheckBypassLife;
            }

            _deadlockLogger.LogWarning(
                "CHECK YIELD: deadlock {Chain} persisted {Age:F0}s with no way around it - " +
                "vehicle {Victim} may pass its {Kind} check (guard {GuardKind} {Guarded} held by V{Holder}) once, " +
                "on its next clearance request (node locks stay strict)",
                string.Join(" → ", cycle.Select(v => $"V{v}")), age.TotalSeconds,
                victim, cw.IsItinerary ? "Itinerary" : cw.IsDistance ? "Distance" : cw.IsMove ? "Move" : "Node",
                cw.IsMove ? "move" : "node", cw.Guarded, cw.Holder);
        }

        private void RequestResolution(List<int> cycle)
        {
            // The fleet manager owns routing: it re-routes one vehicle
            // around the nodes the others hold.
            _ = _channels.DeadlockRequests.Writer.TryWrite(
                new DeadlockResolutionRequest { VehicleIds = cycle });
        }

        // ----------------------------------------------------------------
        // Check table evaluation
        // ----------------------------------------------------------------

        private async Task<TrafficClearance> RunCheckTableAsync(
            int vehicleId,
            int fromNodeId,
            int toNodeId,
            int moveId,
            CancellationToken cancellationToken)
        {
            var result = await RunTableChecksAsync(
                vehicleId, fromNodeId, toNodeId, moveId, cancellationToken);
            // Area capacity last, so a slot is only reserved once every other
            // check has passed.
            if (result == TrafficClearance.Granted)
                return EvaluateAreaEntry(vehicleId, fromNodeId, toNodeId);
            // Held by a table check: if this move also enters a full zone, the
            // vehicle is still an entry waiter (11/26: V4 held by a Node check
            // at 7482 never reached the area check, so it was not seen as
            // waiting and it blocked V3 inside the zone).
            MarkAreaWaitIfFull(vehicleId, fromNodeId, toNodeId);
            return result;
        }

        private void MarkAreaWaitIfFull(int vehicleId, int fromNodeId, int toNodeId)
        {
            if (_areas.Count == 0) return;
            if (_graphHolder.Graph?.IsDestinationOnly(fromNodeId) == true) return;
            for (var i = 0; i < _areas.Count; i++)
            {
                var area = _areas[i];
                if (area.Capacity <= 0) continue;
                if (!area.Nodes.Contains(toNodeId) || area.Nodes.Contains(fromNodeId)) continue;
                lock (_trafficLock)
                {
                    var now = DateTime.UtcNow;
                    var occ = AreaOccupantsLocked(i, now);
                    if (!occ.Contains(vehicleId) && occ.Count >= area.Capacity)
                        _areaWaiting[vehicleId] = (i, now);
                }
            }
        }

        private async Task<TrafficClearance> RunTableChecksAsync(
            int vehicleId,
            int fromNodeId,
            int toNodeId,
            int moveId,
            CancellationToken cancellationToken)
        {
            // One-shot deadlock yield: this vehicle may pass its checks once.
            bool bypass = false;
            lock (_trafficLock)
            {
                if (_checkBypass.TryGetValue(vehicleId, out var expiry))
                {
                    bypass = expiry > DateTime.UtcNow;
                    _checkBypass.Remove(vehicleId);
                }
                if (!bypass) _checkWaits.Remove(vehicleId); // re-set by a failing check
            }
            if (bypass)
            {
                _deadlockLogger.LogWarning(
                    "CHECK YIELD used: vehicle {VehicleId} enters node {NodeId} " +
                    "(from {From}) past its checks to break a deadlock",
                    vehicleId, toNodeId, fromNodeId);
                return TrafficClearance.Granted;
            }

            var nodeChecks = _checkTable.GetNodeChecks(toNodeId);
            // Move-owned checks: VMM move key = fromNode * multiplier + toNode
            // (multiplier from Traffic:MoveCheckKeyMultiplier, default 10000)
            var moveChecks = _checkTable.GetMoveChecks(
                fromNodeId * _moveKeyMultiplier + toNodeId);
            if (nodeChecks.Count == 0 && moveChecks.Count == 0)
                return TrafficClearance.Granted;

            foreach (var check in nodeChecks.Concat(moveChecks))
            {
                var result = await EvaluateCheckAsync(
                    check, vehicleId, fromNodeId, toNodeId,
                    cancellationToken);

                if (result != TrafficClearance.Granted)
                {
                    var w = GetVehicleCheckWait(vehicleId);
                    _lockLogger.LogDebug(
                        "Check {CheckId} ({CheckType}) failed for " +
                        "vehicle {VehicleId} at node {NodeId}: {Result}{Detail}",
                        check.CheckId, check.CheckType,
                        vehicleId, toNodeId, result,
                        w is null ? "" :
                            $" - guard {(w.Value.IsMove ? "move" : "node")} " +
                            $"{w.Value.GuardedId} held by V{w.Value.HolderVehicleId}");
                    return result;
                }
            }

            return TrafficClearance.Granted;
        }

        private async Task<TrafficClearance> EvaluateCheckAsync(
            CheckRecord check,
            int vehicleId,
            int fromNodeId,
            int toNodeId,
            CancellationToken cancellationToken)
        {
            return check.CheckType switch
            {
                // Node / Distance: guarded node held by another vehicle.
                // Move: guarded move held by another vehicle.
                // A check with a distance only blocks when the holder is
                // closer than that to the owner node. A vehicle's own locks
                // never block its own checks.
                CheckType.Node or CheckType.Distance =>
                    EvaluateGuardCheck(check, vehicleId, toNodeId, false),

                CheckType.Move =>
                    EvaluateGuardCheck(check, vehicleId, toNodeId, true),

                CheckType.Aplus when check.AplusMacroName is not null =>
                    await _customization.EvaluateScriptCheckAsync(
                        check.AplusMacroName,
                        vehicleId,
                        fromNodeId,
                        toNodeId,
                        cancellationToken),

                CheckType.Itinerary or CheckType.NodeWithItinerary =>
                    EvaluateItineraryCheck(check, vehicleId, fromNodeId, toNodeId),

                _ => TrafficClearance.Granted,
            };
        }

        /// <summary>
        /// Itinerary / NodeWithItinerary (VMM definition): the check
        /// passes if the guarded node (column E) is not locked by another
        /// vehicle, or if the tested node is NOT in the rest of the
        /// vehicle's itinerary. Tested node: E for Itinerary, the alternate
        /// node (column F) for NodeWithItinerary. So it holds only when the
        /// guarded node is locked AND the vehicle's route still needs the
        /// tested node. Itinerary range: current node -> destination.
        /// NodeWithItinerary range: lock-to marker (furthest route node the
        /// vehicle already holds) -> destination (Tim Grell, 11/24).
        /// </summary>
        private TrafficClearance EvaluateItineraryCheck(
            CheckRecord check, int vehicleId, int fromNodeId, int ownerNodeId)
        {
            var guarded = check.GuardedResourceId;
            var block = _blockingState.GetNodeBlock(guarded);
            if (block is null) return TrafficClearance.Granted;      // not locked

            var holder = block.LockedByVehicleId;
            if (holder is int own && own == vehicleId)
                return TrafficClearance.Granted;                     // own lock
            if (holder is int ah && GuardWaivedByAreaWait(vehicleId, ah, ownerNodeId))
                return TrafficClearance.Granted;

            var tested = check.CheckType == CheckType.NodeWithItinerary
                         && check.ItineraryNodeId > 0
                ? check.ItineraryNodeId : guarded;

            // VMM markers. Itinerary: from the vehicle's current marker
            // (its current node) to the destination. NodeWithItinerary: from
            // the lock-to marker (the furthest route node this vehicle already
            // holds) to the destination.
            var veh = _registry.GetById(vehicleId);
            var route = veh?.PlannedRouteNodeIds;
            var downstream = false;
            var startIdx = 0;
            if (route is { Count: > 0 })
            {
                var cur = -1;
                var curNode = veh!.CurrentNodeId ?? fromNodeId;
                for (var i = 0; i < route.Count && cur < 0; i++)
                    if (route[i] == curNode) cur = i;
                for (var i = 0; i < route.Count && cur < 0; i++)
                    if (route[i] == fromNodeId) cur = i;
                startIdx = Math.Max(cur, 0);

                if (check.CheckType == CheckType.NodeWithItinerary)
                {
                    var lockTo = startIdx;
                    for (var i = startIdx; i < route.Count; i++)
                        if (_blockingState.GetNodeBlock(route[i])?.LockedByVehicleId
                                is int lh && lh == vehicleId)
                            lockTo = i;
                    startIdx = lockTo;
                }

                for (var i = startIdx; i < route.Count; i++)
                    if (route[i] == tested) { downstream = true; break; }
            }

            _lockLogger.LogDebug(
                "{Type} check {CheckId}: vehicle {VehicleId} entering node {Owner}; " +
                "guard node {Guarded} locked by {Holder}, node {Tested} " +
                "{InRoute} between marker {Marker} and destination -> {Result}",
                check.CheckType, check.CheckId, vehicleId, ownerNodeId, guarded,
                holder is int hh ? "V" + hh : "engineer block", tested,
                downstream ? "IS" : "is not",
                route is { Count: > 0 } ? route[startIdx] : 0,
                downstream ? "hold" : "clear");

            if (!downstream) return TrafficClearance.Granted;

            if (holder is int h)
                NoteCheckWait(vehicleId, h, guarded, false, false, true);
            return TrafficClearance.Hold;
        }

        /// <summary>
        /// Guard check (Node, Move or Distance type). The guarded node (or
        /// move) blocks the vehicle entering the owner node only while
        /// another vehicle holds it. If the check has a distance (mm), the
        /// holder only blocks while it is closer than that to the owner
        /// node; deeper in the spur than that, the traversing vehicle may
        /// pass. The holder's position is its last reported node (the
        /// distance along its current move is not used yet).
        /// </summary>
        private TrafficClearance EvaluateGuardCheck(
            CheckRecord check, int vehicleId, int ownerNodeId, bool guardIsMove)
        {
            NodeBlockRecord? nodeBlock = null;
            int? holder;

            if (guardIsMove)
            {
                // (guarded id for display: the guarded move's id)
                if (!_checkTable.TryGetMoveId(
                        check.GuardedResourceId, out var guardedMoveId))
                    return TrafficClearance.Granted;
                var moveBlock = _blockingState.GetMoveBlock(guardedMoveId);
                if (moveBlock is null) return TrafficClearance.Granted;
                holder = moveBlock.LockedByVehicleId;
            }
            else
            {
                nodeBlock = _blockingState.GetNodeBlock(check.GuardedResourceId);
                if (nodeBlock is null) return TrafficClearance.Granted;
                holder = nodeBlock.LockedByVehicleId;
            }

            // Engineer block: always blocks
            if (holder is not int h) return TrafficClearance.Hold;
            if (h == vehicleId) return TrafficClearance.Granted;
            if (GuardWaivedByAreaWait(vehicleId, h, ownerNodeId)) return TrafficClearance.Granted;

            // No distance given: plain check
            if (check.DistanceMm is not int limitMm)
            {
                NoteCheckWait(vehicleId, h, check.GuardedResourceId, guardIsMove);
                return TrafficClearance.Hold;
            }

            if (!_graphHolder.IsReady) return TrafficClearance.Hold;
            var graph = _graphHolder.GetRequired();

            var holderNodeId = _registry.GetById(h)?.CurrentNodeId;
            var owner = graph.GetNode(ownerNodeId);
            var at = holderNodeId.HasValue
                ? graph.GetNode(holderNodeId.Value) : null;
            if (owner is null || at is null) return TrafficClearance.Hold;

            var dx = Convert.ToDouble(owner.Position.X)
                   - Convert.ToDouble(at.Position.X);
            var dy = Convert.ToDouble(owner.Position.Y)
                   - Convert.ToDouble(at.Position.Y);
            var distMm = Math.Sqrt(dx * dx + dy * dy) * 10.0; // map is cm

            var clear = distMm > limitMm;
            if (!clear) NoteCheckWait(vehicleId, h, check.GuardedResourceId, guardIsMove, true);
            _lockLogger.LogDebug(
                "Distance check {CheckId}: vehicle {VehicleId} entering node " +
                "{Owner}; {Kind} {Guarded} held by {Holder} at node {At}, " +
                "{Dist:F0} mm from owner (limit {Limit} mm) -> {Result}",
                check.CheckId, vehicleId, ownerNodeId,
                guardIsMove ? "move" : "node", check.GuardedResourceId, h,
                holderNodeId, distMm, limitMm, clear ? "clear" : "hold");
            return clear ? TrafficClearance.Granted : TrafficClearance.Hold;
        }

        // ----------------------------------------------------------------
        // Contention tracking helpers
        // ----------------------------------------------------------------

        private void NoteCheckWait(
            int vehicleId, int holderVehicleId, int guardedId, bool isMove,
            bool isDistance = false, bool isItinerary = false)
        {
            lock (_trafficLock)
                _checkWaits[vehicleId] =
                    (holderVehicleId, guardedId, isMove, isDistance, isItinerary);
        }

        /// <summary>
        /// The check currently holding a vehicle, if any: the vehicle that
        /// holds the guarded node (or move) and the guarded id. Used by the
        /// dashboard popup.
        /// </summary>
        public (int HolderVehicleId, int GuardedId, bool IsMove)?
            GetVehicleCheckWait(int vehicleId)
        {
            lock (_trafficLock)
                return _checkWaits.TryGetValue(vehicleId, out var cw)
                    ? (cw.Holder, cw.Guarded, cw.IsMove)
                    : null;
        }

        private void RecordContention(int vehicleId, int wantedNodeId)
        {
            lock (_trafficLock)
            {
                var key = (vehicleId, wantedNodeId);
                if (!_contentionTicks.ContainsKey(key))
                    _contentionTicks[key] = 0;
            }
        }

        private void ClearContention(int vehicleId, int wantedNodeId)
        {
            lock (_trafficLock)
            {
                _contentionTicks.Remove((vehicleId, wantedNodeId));
            }
        }
    }
}
