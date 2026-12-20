using System;
using UnityEngine;

namespace AssetStudioFixtures
{
    [Serializable]
    public sealed class GraphEdges
    {
        public string label;
        [SerializeReference] public GraphNode[] children;
    }

    [Serializable]
    public abstract class GraphNode
    {
        [SerializeReference] public GraphNode next;
        public GraphEdges group;
    }

    [Serializable] public sealed class GraphBranch : GraphNode { public int weight; }
    [Serializable] public sealed class GraphLeaf : GraphNode { public float radius; }

    public sealed class ManagedGraphHost : MonoBehaviour
    {
        [SerializeReference] public GraphNode root;
        [SerializeReference] public GraphNode[] aliases;
        public int marker;
    }
}
