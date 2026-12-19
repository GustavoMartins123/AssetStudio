using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace AssetStudio;

/// <summary>Recreates editor subassets using document-local file IDs. Runtime hashes are never file IDs.</summary>
internal sealed class AnimatorControllerYaml
{
    private readonly AnimatorController source;
    private readonly Dictionary<uint, string> names = new();
    private readonly HashSet<uint> parameters = new();
    private readonly IReadOnlyList<string?> clips;
    private readonly StringBuilder documents = new();
    private long nextId = 110000000;

    public AnimatorControllerYaml(AnimatorController controller, IReadOnlyList<string?> clipReferences)
    {
        source = controller;
        clips = clipReferences;
        foreach (var pair in source.m_TOS ?? [])
        {
            if (!names.TryAdd(pair.Key, pair.Value) && names[pair.Key] != pair.Value)
                throw Error($"Conflicting strings for hash {pair.Key}.");
        }
    }

    private InvalidDataException Error(string message) => new($"AnimatorController '{source.m_Name}': {message}");
    private static string Quote(string value) => JsonSerializer.Serialize(value);
    private static string Local(long id) => "{fileID: " + id.ToString(CultureInfo.InvariantCulture) + "}";
    private static int Bit(bool flag) => flag ? 1 : 0;
    private static string F(float value) => float.IsFinite(value)
        ? value.ToString("R", CultureInfo.InvariantCulture)
        : throw new InvalidDataException("Non-finite AnimatorController value.");

    private string Name(uint id) => names.TryGetValue(id, out var name)
        ? name : throw Error($"String table entry {id} is missing.");
    private string OptionalName(uint id) => id is 0 or uint.MaxValue ? "" : Name(id);
    private string Parameter(uint id) => parameters.Contains(id)
        ? Name(id) : throw Error($"Unknown parameter {id}.");
    private string OptionalParameter(uint id) => id is 0 or uint.MaxValue ? "" : Parameter(id);
    private static void ListHeader(StringBuilder output, string key, int count)
        => output.AppendLine(key + (count == 0 ? ": []" : ":"));

    private static StringBuilder Document(int classId, long fileId, string type, string name, bool main = false)
    {
        var output = new StringBuilder();
        if (main) output.AppendLine("%YAML 1.1").AppendLine("%TAG !u! tag:unity3d.com,2011:");
        output.AppendLine($"--- !u!{classId} &{fileId}").AppendLine(type + ":")
            .AppendLine(main ? "  m_ObjectHideFlags: 0" : "  m_ObjectHideFlags: 1")
            .AppendLine("  m_CorrespondingSourceObject: {fileID: 0}")
            .AppendLine("  m_PrefabInstance: {fileID: 0}")
            .AppendLine("  m_PrefabAsset: {fileID: 0}")
            .AppendLine("  m_Name: " + Quote(name));
        return output;
    }

    public static string WriteOverride(AnimatorOverrideController controller, string baseController,
        IReadOnlyList<(string Original, string Replacement)> overrides)
    {
        var output = Document(221, 22100000, "AnimatorOverrideController", controller.m_Name, true);
        output.AppendLine("  m_Controller: " + baseController);
        ListHeader(output, "  m_Clips", overrides.Count);
        foreach (var pair in overrides)
        {
            output.AppendLine("  - m_OriginalClip: " + pair.Original)
                .AppendLine("    m_OverrideClip: " + pair.Replacement);
        }
        return output.ToString();
    }

    public string Write()
    {
        var data = source.m_Controller ?? throw Error("Missing controller constants.");
        var output = Document(91, 9100000, "AnimatorController", source.m_Name, true);
        output.AppendLine("  serializedVersion: 5");
        var values = data.m_Values?.m_ValueArray ?? [];
        ListHeader(output, "  m_AnimatorParameters", values.Length);
        foreach (var p in values)
        {
            if (!parameters.Add(p.m_ID)) throw Error($"Duplicate parameter {p.m_ID}.");
            var defaults = data.m_DefaultValues;
            string number = "0";
            int integer = 0, boolean = 0;
            switch (p.m_Type)
            {
                case 1 when defaults?.m_FloatValues is { } floats && p.m_Index < floats.Length:
                    number = F(floats[p.m_Index]);
                    break;
                case 3 when defaults?.m_IntValues is { } ints && p.m_Index < ints.Length:
                    integer = ints[p.m_Index];
                    break;
                case 4 or 9 when defaults?.m_BoolValues is { } bools && p.m_Index < bools.Length:
                    boolean = Bit(bools[p.m_Index]);
                    break;
                default:
                    throw Error($"Parameter {Name(p.m_ID)} has invalid type/index {p.m_Type}/{p.m_Index}.");
            }
            output.AppendLine("  - m_Name: " + Quote(Name(p.m_ID)))
                .AppendLine($"    m_Type: {p.m_Type}")
                .AppendLine("    m_DefaultFloat: " + number)
                .AppendLine($"    m_DefaultInt: {integer}")
                .AppendLine($"    m_DefaultBool: {boolean}")
                .AppendLine("    m_Controller: {fileID: 9100000}");
        }

        var layers = data.m_LayerArray ?? throw Error("Missing layer table.");
        ListHeader(output, "  m_AnimatorLayers", layers.Length);
        var machines = new Dictionary<uint, LayerGraph>();
        for (var i = 0; i < layers.Length; ++i)
        {
            var layer = layers[i];
            if (layer.m_StateMachineMotionSetIndex != 0) continue;
            if (data.m_StateMachineArray == null || layer.m_StateMachineIndex >= data.m_StateMachineArray.Length)
                throw Error($"Layer {i} references missing state machine {layer.m_StateMachineIndex}.");
            var graph = WriteMachine(data.m_StateMachineArray[layer.m_StateMachineIndex], Name(layer.m_Binding), i);
            if (!machines.TryAdd(layer.m_StateMachineIndex, graph))
                throw Error($"State machine {layer.m_StateMachineIndex} has multiple unsynchronized layers.");
        }

        foreach (var layer in layers)
        {
            if (!machines.TryGetValue(layer.m_StateMachineIndex, out var graph))
                throw Error($"Missing base layer for synchronized state machine {layer.m_StateMachineIndex}.");
            var synced = layer.m_StateMachineMotionSetIndex != 0;
            output.AppendLine("  - serializedVersion: 5")
                .AppendLine("    m_Name: " + Quote(Name(layer.m_Binding)))
                .AppendLine("    m_StateMachine: " + Local(synced ? 0 : graph.Root.Id))
                .AppendLine("    m_Mask: " + Local(WriteMask(layer)));
            var motions = new List<(long Id, string Motion)>();
            if (synced)
            {
                for (int i = 0; i < graph.States.Length; ++i)
                {
                    var motion = WriteMotion(graph.States[i], layer.m_StateMachineMotionSetIndex);
                    if (motion != null) motions.Add((graph.StateIds[i], motion));
                }
            }
            ListHeader(output, "    m_Motions", motions.Count);
            foreach (var motion in motions)
                output.AppendLine("    - serializedVersion: 1")
                    .AppendLine("      m_State: " + Local(motion.Id))
                    .AppendLine("      m_Motion: " + motion.Motion);
            output.AppendLine("    m_Behaviours: []")
                .AppendLine($"    m_BlendingMode: {layer.m_LayerBlendingMode}")
                .AppendLine($"    m_SyncedLayerIndex: {(synced ? graph.LayerIndex : -1)}")
                .AppendLine("    m_DefaultWeight: " + F(layer.m_DefaultWeight))
                .AppendLine($"    m_IKPass: {Bit(layer.m_IKPass)}")
                .AppendLine($"    m_SyncedLayerAffectsTiming: {Bit(layer.m_SyncedLayerAffectsTiming)}")
                .AppendLine("    m_Controller: {fileID: 9100000}");
        }
        return output.Append(documents).ToString();
    }

    private long WriteMask(LayerConstant layer)
    {
        var transforms = layer.m_SkeletonMask?.m_Data ?? [];
        var body = layer.m_BodyMask;
        if (transforms.Length == 0 && (body == null ||
            (body.word0 == uint.MaxValue && body.word1 == uint.MaxValue && body.word2 == uint.MaxValue)))
            return 0;
        long id = nextId++;
        var mask = Document(319, id, "AvatarMask", Name(layer.m_Binding));
        if (body != null)
        {
            // Unity serializes the thirteen AvatarMaskBodyPart switches as a little-endian uint array.
            mask.Append("  m_Mask: ");
            for (int i = 0; i < 13; ++i) mask.Append((body.word0 & (1u << i)) != 0 ? "01000000" : "00000000");
            mask.AppendLine();
        }
        ListHeader(mask, "  m_Elements", transforms.Length);
        foreach (var element in transforms)
            mask.AppendLine("  - m_Path: " + Quote(OptionalName(element.m_PathHash)))
                .AppendLine("    m_Weight: " + F(element.m_Weight));
        documents.Append(mask);
        return id;
    }

    private sealed class Machine(long id, string name, Machine? parent)
    {
        public long Id { get; } = id;
        public string Name { get; } = name;
        public Machine? Parent { get; } = parent;
        public List<int> Children { get; } = new();
        public Dictionary<string, Machine> Nested { get; } = new(StringComparer.Ordinal);
        public List<long> Entries { get; } = new();
        public List<long> Exits { get; } = new();
        public List<long> Any { get; } = new();
        public long Default { get; set; }
    }

    private sealed record LayerGraph(int LayerIndex, Machine Root, StateConstant[] States, long[] StateIds);
    private readonly record struct Destination(long State, long Machine, bool Exit);

    private LayerGraph WriteMachine(StateMachineConstant data, string name, int layerIndex)
    {
        var states = data.m_StateConstantArray ?? [];
        var selectors = data.m_SelectorStateConstantArray ?? [];
        var ids = new long[states.Length];
        var root = new Machine(nextId++, name, null);
        var machines = new List<Machine> { root };
        var selectorMachines = new Machine[selectors.Length];

        Machine GetMachine(string path)
        {
            if (path == name || path.Length == 0) return root;
            if (path.StartsWith(name + ".", StringComparison.Ordinal)) path = path[(name.Length + 1)..];
            var owner = root;
            foreach (var segment in path.Split('.'))
            {
                if (segment.Length == 0) throw Error($"Malformed state machine path '{path}'.");
                if (!owner.Nested.TryGetValue(segment, out var child))
                {
                    child = new Machine(nextId++, segment, owner);
                    owner.Nested.Add(segment, child);
                    machines.Add(child);
                }
                owner = child;
            }
            return owner;
        }

        for (int i = 0; i < states.Length; ++i)
        {
            ids[i] = nextId++;
            var state = states[i];
            var stateName = Name(state.m_NameID);
            string path = OptionalName(state.m_FullPathID);
            var owner = path.EndsWith("." + stateName, StringComparison.Ordinal)
                ? GetMachine(path[..^(stateName.Length + 1)]) : root;
            owner.Children.Add(i);
        }
        if (states.Length != 0)
        {
            if (data.m_DefaultState >= ids.Length) throw Error($"Invalid default state {data.m_DefaultState}.");
            root.Default = ids[data.m_DefaultState];
        }
        for (int i = 0; i < selectors.Length; ++i)
            selectorMachines[i] = GetMachine(OptionalName(selectors[i].m_FullPathID));

        Destination Resolve(uint destination)
        {
            if (destination < ids.Length) return new(ids[destination], 0, false);
            if (destination == uint.MaxValue) return new(0, 0, true);
            uint index = destination >= 30000 ? destination - 30000 : destination - (uint)ids.Length;
            if (index >= selectors.Length) throw Error($"Unknown transition destination {destination}.");
            return selectors[index].m_isEntry
                ? new Destination(0, selectorMachines[index].Id, false)
                : new Destination(0, 0, true);
        }

        foreach (var any in data.m_AnyStateTransitionConstantArray ?? [])
            root.Any.Add(WriteTransition(any, Resolve(any.m_DestinationState)));
        for (int i = 0; i < selectors.Length; ++i)
        {
            var selector = selectors[i];
            var machine = selectorMachines[i];
            foreach (var tr in selector.m_TransitionConstantArray ?? [])
            {
                var destination = Resolve(tr.m_Destination);
                if (selector.m_isEntry && tr.m_ConditionConstantArray is not { Length: > 0 } && destination.State != 0)
                {
                    machine.Default = destination.State;
                    continue;
                }
                if (!selector.m_isEntry && machine.Parent == null && destination.Exit) continue;
                var id = nextId++;
                var entry = Document(1109, id, "AnimatorTransition", "");
                WriteConditions(entry, tr.m_ConditionConstantArray, destination);
                documents.Append(entry);
                (selector.m_isEntry ? machine.Entries : machine.Exits).Add(id);
            }
        }

        for (int i = 0; i < states.Length; ++i)
        {
            var state = states[i];
            var output = Document(1102, ids[i], "AnimatorState", Name(state.m_NameID));
            output.AppendLine("  serializedVersion: 6")
                .AppendLine("  m_Speed: " + F(state.m_Speed))
                .AppendLine("  m_CycleOffset: " + F(state.m_CycleOffset));
            var transitions = state.m_TransitionConstantArray ?? [];
            ListHeader(output, "  m_Transitions", transitions.Length);
            foreach (var transition in transitions)
                output.AppendLine("  - " + Local(WriteTransition(transition, Resolve(transition.m_DestinationState))));
            output.AppendLine("  m_StateMachineBehaviours: []")
                .AppendLine("  m_Position: {x: 50, y: 50, z: 0}")
                .AppendLine($"  m_IKOnFeet: {Bit(state.m_IKOnFeet)}")
                .AppendLine($"  m_WriteDefaultValues: {Bit(state.m_WriteDefaultValues)}")
                .AppendLine($"  m_Mirror: {Bit(state.m_Mirror)}");
            var bindings = new (string Key, uint Id)[] { ("Speed", state.m_SpeedParamID), ("Mirror", state.m_MirrorParamID),
                ("CycleOffset", state.m_CycleOffsetParamID), ("Time", state.m_TimeParamID) };
            foreach (var (key, param) in bindings)
                output.AppendLine($"  m_{key}ParameterActive: {Bit(param is not (0 or uint.MaxValue))}");
            output.AppendLine("  m_Motion: " + (WriteMotion(state, 0) ?? Local(0)))
                .AppendLine("  m_Tag: " + Quote(OptionalName(state.m_TagID)));
            foreach (var (key, param) in bindings)
                output.AppendLine($"  m_{key}Parameter: " + Quote(OptionalParameter(param)));
            documents.Append(output);
        }
        foreach (var machine in machines)
        {
            var output = Document(1107, machine.Id, "AnimatorStateMachine", machine.Name);
            output.AppendLine("  serializedVersion: 6");
            ListHeader(output, "  m_ChildStates", machine.Children.Count);
            int position = 0;
            foreach (var index in machine.Children)
            {
                output.AppendLine("  - serializedVersion: 1")
                    .AppendLine("    m_State: " + Local(ids[index]))
                    .AppendLine($"    m_Position: {{x: {300 + position % 4 * 260}, y: {60 + position / 4 * 100}, z: 0}}");
                ++position;
            }
            ListHeader(output, "  m_ChildStateMachines", machine.Nested.Count);
            foreach (var nested in machine.Nested.Values)
            {
                output.AppendLine("  - serializedVersion: 1")
                    .AppendLine("    m_StateMachine: " + Local(nested.Id))
                    .AppendLine($"    m_Position: {{x: {300 + position % 4 * 260}, y: {60 + position / 4 * 100}, z: 0}}");
                ++position;
            }
            ListHeader(output, "  m_AnyStateTransitions", machine.Any.Count);
            foreach (var id in machine.Any) output.AppendLine("  - " + Local(id));
            ListHeader(output, "  m_EntryTransitions", machine.Entries.Count);
            foreach (var id in machine.Entries) output.AppendLine("  - " + Local(id));
            var withExits = machine.Nested.Values.Where(x => x.Exits.Count > 0).ToArray();
            output.AppendLine(withExits.Length == 0 ? "  m_StateMachineTransitions: {}" : "  m_StateMachineTransitions:");
            foreach (var child in withExits)
            {
                output.AppendLine("    " + Local(child.Id) + ":");
                foreach (var id in child.Exits) output.AppendLine("    - " + Local(id));
            }
            output.AppendLine("  m_StateMachineBehaviours: []")
                .AppendLine("  m_AnyStatePosition: {x: 40, y: 40, z: 0}")
                .AppendLine("  m_EntryPosition: {x: 40, y: 140, z: 0}")
                .AppendLine("  m_ExitPosition: {x: 40, y: 240, z: 0}")
                .AppendLine("  m_ParentStateMachinePosition: {x: 40, y: 340, z: 0}")
                .AppendLine("  m_DefaultState: " + Local(machine.Default));
            documents.Append(output);
        }
        return new LayerGraph(layerIndex, root, states, ids);
    }

    private long WriteTransition(TransitionConstant transition, Destination destination)
    {
        var id = nextId++;
        var output = Document(1101, id, "AnimatorStateTransition", OptionalName(transition.m_UserID));
        var conditions = transition.m_ConditionConstantArray ?? [];
        var exit = conditions.SingleOrDefault(c => c.m_ConditionMode == 5);
        WriteConditions(output, conditions, destination);
        output.AppendLine("  serializedVersion: 3")
            .AppendLine("  m_TransitionDuration: " + F(transition.m_TransitionDuration))
            .AppendLine("  m_TransitionOffset: " + F(transition.m_TransitionOffset))
            .AppendLine("  m_ExitTime: " + F(exit == null ? transition.m_ExitTime : exit.m_ExitTime))
            .AppendLine($"  m_HasExitTime: {Bit(transition.m_HasExitTime || exit != null)}")
            .AppendLine($"  m_HasFixedDuration: {Bit(transition.m_HasFixedDuration)}")
            .AppendLine($"  m_InterruptionSource: {transition.m_InterruptionSource}")
            .AppendLine($"  m_OrderedInterruption: {Bit(transition.m_OrderedInterruption)}")
            .AppendLine($"  m_CanTransitionToSelf: {Bit(transition.m_CanTransitionToSelf)}");
        documents.Append(output);
        return id;
    }

    private void WriteConditions(StringBuilder output, ConditionConstant[]? conditions, Destination destination)
    {
        var tests = (conditions ?? []).Where(c => c.m_ConditionMode != 5).ToArray();
        ListHeader(output, "  m_Conditions", tests.Length);
        foreach (var condition in tests)
        {
            if (condition.m_ConditionMode is not (1 or 2 or 3 or 4 or 6 or 7))
                throw Error($"Unknown condition mode {condition.m_ConditionMode}.");
            // The Unity editor's serialized field really is named 'Treshold'.
            output.AppendLine($"  - m_ConditionMode: {condition.m_ConditionMode}")
                .AppendLine("    m_ConditionEvent: " + Quote(Parameter(condition.m_EventID)))
                .AppendLine("    m_EventTreshold: " + F(condition.m_EventThreshold));
        }
        output.AppendLine("  m_DstStateMachine: " + Local(destination.Machine))
            .AppendLine("  m_DstState: " + Local(destination.State))
            .AppendLine("  m_Solo: 0")
            .AppendLine("  m_Mute: 0")
            .AppendLine($"  m_IsExit: {Bit(destination.Exit)}");
    }

    private string? WriteMotion(StateConstant state, uint motionSet)
    {
        var indices = state.m_BlendTreeConstantIndexArray ?? [];
        var trees = state.m_BlendTreeConstantArray ?? [];
        if (indices.Length == 0 && trees.Length == 0) return null;
        if (motionSet >= indices.Length) throw Error($"Missing motion set {motionSet} in {Name(state.m_NameID)}.");
        var treeIndex = indices[motionSet];
        if (treeIndex == -1) return null;
        if ((uint)treeIndex >= trees.Length) throw Error($"Unknown blend tree {treeIndex} in {Name(state.m_NameID)}.");
        var nodes = trees[treeIndex].m_NodeArray;
        if (nodes == null || nodes.Length == 0) throw Error($"Blend tree {treeIndex} has no root node.");

        // Post-order traversal keeps nested trees bounded by the node table, even for malformed input.
        var pending = new Stack<(uint Index, bool Finish)>();
        var visiting = new HashSet<uint>();
        var refs = new string[nodes.Length];
        pending.Push((0, false));
        while (pending.TryPop(out var current))
        {
            uint index = current.Index;
            if (index >= nodes.Length) throw Error($"Blend tree child {index} is out of range.");
            if (refs[index] != null) continue;
            var node = nodes[index];
            var children = node.m_ChildIndices ?? [];
            if (children.Length == 0)
            {
                uint clipIndex = node.m_ClipID;
                if (clipIndex == uint.MaxValue)
                {
                    refs[index] = Local(0);
                    continue;
                }
                if (source.version is { Length: >= 2 } version && version[0] == 4 && version[1] >= 5)
                    clipIndex = node.m_ClipIndex;
                else if (state.m_LeafInfoArray is { Length: > 0 } leaves)
                {
                    var leaf = leaves.SingleOrDefault(l => Array.IndexOf(l.m_IDArray, node.m_ClipID) >= 0)
                        ?? throw Error($"Clip identifier {node.m_ClipID} has no leaf binding.");
                    clipIndex = checked(leaf.m_IndexOffset + (uint)Array.IndexOf(leaf.m_IDArray, node.m_ClipID));
                }
                if (clipIndex >= clips.Count || clips[(int)clipIndex] is not { } reference)
                    throw Error($"Unresolved clip {clipIndex} in state '{Name(state.m_NameID)}'.");
                refs[index] = reference;
                continue;
            }
            if (!current.Finish)
            {
                if (!visiting.Add(index)) throw Error($"Cyclic blend tree at node {index}.");
                pending.Push((index, true));
                for (int j = children.Length - 1; j >= 0; --j) pending.Push((children[j], false));
                continue;
            }
            visiting.Remove(index);
            var id = nextId++;
            var output = Document(206, id, "BlendTree", Name(state.m_NameID));
            var thresholds = node.m_Blend1dData?.m_ChildThresholdArray ?? node.m_ChildThresholdArray;
            var positions = node.m_Blend2dData?.m_ChildPositionArray;
            var direct = node.m_BlendDirectData?.m_ChildBlendEventIDArray;
            if (node.m_BlendType > 4 ||
                node.m_BlendType == 0 && thresholds?.Length != children.Length ||
                node.m_BlendType is 1 or 2 or 3 && positions?.Length != children.Length ||
                node.m_BlendType == 4 && direct?.Length != children.Length)
                throw Error($"Invalid blend type or child data in '{Name(state.m_NameID)}', node {index}.");
            output.AppendLine("  m_Childs:");
            for (int j = 0; j < children.Length; ++j)
            {
                var child = nodes[children[j]];
                var pos = node.m_BlendType is 1 or 2 or 3 ? positions![j] : default;
                output.AppendLine("  - serializedVersion: 2")
                    .AppendLine("    m_Motion: " + refs[children[j]])
                    .AppendLine("    m_Threshold: " + F(node.m_BlendType == 0 ? thresholds![j] : 0))
                    .AppendLine($"    m_Position: {{x: {F(pos.X)}, y: {F(pos.Y)}}}")
                    .AppendLine("    m_TimeScale: " + F(child.m_Duration))
                    .AppendLine("    m_CycleOffset: " + F(child.m_CycleOffset))
                    .AppendLine("    m_DirectBlendParameter: " + Quote(node.m_BlendType == 4 ? Parameter(direct![j]) : ""))
                    .AppendLine($"    m_Mirror: {Bit(child.m_Mirror)}");
            }
            output.AppendLine("  m_BlendParameter: " + Quote(node.m_BlendType == 4 ? "" : Parameter(node.m_BlendEventID)))
                .AppendLine("  m_BlendParameterY: " + Quote(node.m_BlendType is 1 or 2 or 3 ? Parameter(node.m_BlendEventYID) : ""))
                .AppendLine("  m_MinThreshold: " + F(node.m_BlendType == 0 ? thresholds!.Min() : 0))
                .AppendLine("  m_MaxThreshold: " + F(node.m_BlendType == 0 ? thresholds!.Max() : 1))
                .AppendLine("  m_UseAutomaticThresholds: 0")
                .AppendLine($"  m_NormalizedBlendValues: {Bit(node.m_BlendDirectData?.m_NormalizedBlendValues == true)}")
                .AppendLine($"  m_BlendType: {node.m_BlendType}");
            documents.Append(output);
            refs[index] = Local(id);
        }
        return refs[0];
    }
}
