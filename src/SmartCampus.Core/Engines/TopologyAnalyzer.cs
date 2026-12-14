using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;

namespace SmartCampus.Core.Engines;

public sealed class TopologyAnalyzer : ITopologyAnalyzer
{
    public TopologyAnalysisResult Analyze(
        IEnumerable<TopologyNodeInput> nodes,
        IEnumerable<TopologyEdgeInput> edges)
    {
        var nodeMap = nodes.ToDictionary(n => n.DeviceId);
        var adjacency = new Dictionary<int, List<int>>(nodeMap.Count);

        foreach (var id in nodeMap.Keys)
        {
            adjacency[id] = new List<int>();
        }

        foreach (var edge in edges)
        {
            if (!edge.IsActive) continue;
            if (!nodeMap.ContainsKey(edge.SourceDeviceId) || !nodeMap.ContainsKey(edge.TargetDeviceId)) continue;
            if (edge.SourceDeviceId == edge.TargetDeviceId) continue;

            adjacency[edge.SourceDeviceId].Add(edge.TargetDeviceId);
            adjacency[edge.TargetDeviceId].Add(edge.SourceDeviceId);
        }

        var reachable = new HashSet<int>();
        var rootCauses = new HashSet<int>();
        var suppressedToRoot = new Dictionary<int, int>();
        var rootAffected = new Dictionary<int, List<int>>();

        var roots = nodeMap.Values.Where(n => n.IsRootGateway).OrderBy(n => n.DeviceId).ToList();

        // Step 1: BFS from healthy root gateways across healthy nodes only
        var queue = new Queue<int>();
        foreach (var root in roots)
        {
            if (root.IsUnreachable)
            {
                rootCauses.Add(root.DeviceId);
            }
            else if (reachable.Add(root.DeviceId))
            {
                queue.Enqueue(root.DeviceId);
            }
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var neighborId in adjacency[current])
            {
                var neighbor = nodeMap[neighborId];
                if (neighbor.IsUnreachable)
                {
                    // Directly adjacent to a reachable healthy node -> failure frontier (Root Cause)
                    rootCauses.Add(neighborId);
                    continue;
                }

                if (reachable.Add(neighborId))
                {
                    queue.Enqueue(neighborId);
                }
            }
        }

        // Step 2: Multi-source BFS from root causes through non-reachable nodes to identify suppressed children
        var impactQueue = new Queue<(int NodeId, int RootCauseId)>();
        var impactVisited = new HashSet<int>(reachable);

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

        // Step 3: Any remaining unreachable disconnected/unwired node is its own Root Cause
        foreach (var node in nodeMap.Values.OrderBy(n => n.DeviceId))
        {
            if (node.IsUnreachable &&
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

