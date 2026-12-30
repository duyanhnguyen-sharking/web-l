using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;

namespace SmartCampus.Core.Engines;

public sealed class TopologyAnalyzer : ITopologyAnalyzer
{
    public TopologyAnalysisResult Analyze(
        IEnumerable<TopologyNodeInput> nodes,
        IEnumerable<TopologyEdgeInput> edges)
    {
        var nodeMap = new Dictionary<int, TopologyNodeInput>();
        foreach (var n in nodes)
        {
            nodeMap.TryAdd(n.DeviceId, n);
        }

        var adjacency = new Dictionary<int, HashSet<int>>(nodeMap.Count);
        foreach (var id in nodeMap.Keys)
        {
            adjacency[id] = new HashSet<int>();
        }

        foreach (var edge in edges)
        {
            if (!edge.IsActive) continue;
            if (!nodeMap.ContainsKey(edge.SourceDeviceId) || !nodeMap.ContainsKey(edge.TargetDeviceId)) continue;
            if (edge.SourceDeviceId == edge.TargetDeviceId) continue;

            adjacency[edge.SourceDeviceId].Add(edge.TargetDeviceId);
            adjacency[edge.TargetDeviceId].Add(edge.SourceDeviceId);
        }

        var strictlyReachable = new HashSet<int>();
        var reachable = new HashSet<int>();
        var rootCauses = new HashSet<int>();
        var maintenanceFrontiers = new HashSet<int>();
        var suppressedToRoot = new Dictionary<int, int>();
        var rootAffected = new Dictionary<int, List<int>>();

        var roots = nodeMap.Values.Where(n => n.IsRootGateway).OrderBy(n => n.DeviceId).ToList();

        // Step 1: BFS from healthy, non-maintenance root gateways across healthy, non-maintenance nodes
        var queue = new Queue<int>();
        foreach (var root in roots)
        {
            if (root.IsInMaintenance)
            {
                maintenanceFrontiers.Add(root.DeviceId);
                reachable.Add(root.DeviceId);
            }
            else if (root.IsUnreachable)
            {
                rootCauses.Add(root.DeviceId);
            }
            else if (strictlyReachable.Add(root.DeviceId))
            {
                reachable.Add(root.DeviceId);
                queue.Enqueue(root.DeviceId);
            }
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var neighborId in adjacency[current])
            {
                var neighbor = nodeMap[neighborId];
                if (neighbor.IsInMaintenance)
                {
                    // Maintenance node acts as an intentional suppression boundary, never a Root Cause
                    maintenanceFrontiers.Add(neighborId);
                    reachable.Add(neighborId);
                    continue;
                }

                if (neighbor.IsUnreachable)
                {
                    // Directly adjacent to a reachable healthy node -> failure frontier (Root Cause)
                    rootCauses.Add(neighborId);
                    continue;
                }

                if (strictlyReachable.Add(neighborId))
                {
                    reachable.Add(neighborId);
                    queue.Enqueue(neighborId);
                }
            }
        }

        // Step 2a: Multi-source BFS from real Root Causes through non-strictly-reachable nodes to identify suppressed children
        var impactQueue = new Queue<(int NodeId, int RootCauseId)>();
        var impactVisited = new HashSet<int>(strictlyReachable);
        impactVisited.UnionWith(maintenanceFrontiers);

        foreach (var rcId in rootCauses.OrderBy(id => id))
        {
            rootAffected[rcId] = new List<int>();
            impactVisited.Add(rcId);
            impactQueue.Enqueue((rcId, rcId));
        }

        while (impactQueue.Count > 0)
        {
            var (currentId, rcId) = impactQueue.Dequeue();
            foreach (var neighborId in adjacency[currentId])
            {
                if (!impactVisited.Add(neighborId))
                    continue;

                // Neighbor is cut off from healthy roots and discovered downstream of rcId
                suppressedToRoot[neighborId] = rcId;
                rootAffected[rcId].Add(neighborId);
                impactQueue.Enqueue((neighborId, rcId));
            }
        }

        // Step 2b: Multi-source BFS from Maintenance frontiers — suppress unreachable children behind maintenance
        // without creating false Root Cause alerts, while keeping still-online children reachable.
        if (maintenanceFrontiers.Count > 0)
        {
            var maintQueue = new Queue<(int NodeId, int MaintId)>();
            var maintVisited = new HashSet<int>(impactVisited);

            foreach (var maintId in maintenanceFrontiers.OrderBy(id => id))
            {
                maintVisited.Add(maintId);
                maintQueue.Enqueue((maintId, maintId));
            }

            while (maintQueue.Count > 0)
            {
                var (currentId, maintId) = maintQueue.Dequeue();
                foreach (var neighborId in adjacency[currentId])
                {
                    if (!maintVisited.Add(neighborId))
                        continue;

                    var neighbor = nodeMap[neighborId];
                    if (neighbor.IsUnreachable && !neighbor.IsInMaintenance)
                    {
                        suppressedToRoot[neighborId] = maintId;
                    }
                    else
                    {
                        reachable.Add(neighborId);
                    }

                    maintQueue.Enqueue((neighborId, maintId));
                }
            }
        }

        // Step 3: Any remaining unreachable non-maintenance disconnected/unwired node is its own Root Cause
        foreach (var node in nodeMap.Values.OrderBy(n => n.DeviceId))
        {
            if (node.IsUnreachable &&
                !node.IsInMaintenance &&
                !reachable.Contains(node.DeviceId) &&
                !rootCauses.Contains(node.DeviceId) &&
                !suppressedToRoot.ContainsKey(node.DeviceId))
            {
                rootCauses.Add(node.DeviceId);
                rootAffected[node.DeviceId] = new List<int>();
            }
        }

        var readOnlyAffected = rootAffected.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<int>)kv.Value.OrderBy(x => x).ToList());

        return new TopologyAnalysisResult(
            reachable,
            rootCauses,
            suppressedToRoot,
            readOnlyAffected);
    }
}

