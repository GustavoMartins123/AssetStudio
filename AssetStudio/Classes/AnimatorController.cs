using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AssetStudio
{
    public sealed class HumanPoseMask
    {
        public uint word0;
        public uint word1;
        public uint word2;

        internal HumanPoseMask() { }

        public HumanPoseMask(ObjectReader reader)
        {
            var version = reader.version;

            word0 = reader.ReadUInt32();
            word1 = reader.ReadUInt32();
            if (version[0] > 5 || (version[0] == 5 && version[1] >= 2)) //5.2 and up
            {
                word2 = reader.ReadUInt32();
            }
        }
    }

    public sealed class SkeletonMaskElement
    {
        public uint m_PathHash;
        public float m_Weight;

        internal SkeletonMaskElement() { }

        public SkeletonMaskElement(ObjectReader reader)
        {
            m_PathHash = reader.ReadUInt32();
            m_Weight = reader.ReadSingle();
        }
    }

    public sealed class SkeletonMask
    {
        public SkeletonMaskElement[] m_Data = Array.Empty<SkeletonMaskElement>();

        internal SkeletonMask() { }

        public SkeletonMask(ObjectReader reader)
        {
            int numElements = reader.ReadInt32();
            reader.CheckArrayLength(numElements);
            m_Data = new SkeletonMaskElement[numElements];
            for (int i = 0; i < numElements; i++)
            {
                m_Data[i] = new SkeletonMaskElement(reader);
            }
        }
    }

    public sealed class LayerConstant
    {
        public uint m_StateMachineIndex;
        public uint m_StateMachineMotionSetIndex;
        public HumanPoseMask m_BodyMask = new();
        public SkeletonMask m_SkeletonMask = new();
        public uint m_Binding;
        public int m_LayerBlendingMode;
        public float m_DefaultWeight;
        public bool m_IKPass;
        public bool m_SyncedLayerAffectsTiming;

        internal LayerConstant() { }

        public LayerConstant(ObjectReader reader)
        {
            var version = reader.version;

            m_StateMachineIndex = reader.ReadUInt32();
            m_StateMachineMotionSetIndex = reader.ReadUInt32();
            m_BodyMask = new HumanPoseMask(reader);
            m_SkeletonMask = new SkeletonMask(reader);
            m_Binding = reader.ReadUInt32();
            m_LayerBlendingMode = reader.ReadInt32();
            if (version[0] > 4 || (version[0] == 4 && version[1] >= 2)) //4.2 and up
            {
                m_DefaultWeight = reader.ReadSingle();
            }
            m_IKPass = reader.ReadBoolean();
            if (version[0] > 4 || (version[0] == 4 && version[1] >= 2)) //4.2 and up
            {
                m_SyncedLayerAffectsTiming = reader.ReadBoolean();
            }
            reader.AlignStream();
        }
    }

    public sealed class ConditionConstant
    {
        public uint m_ConditionMode;
        public uint m_EventID;
        public float m_EventThreshold;
        public float m_ExitTime;

        internal ConditionConstant() { }

        public ConditionConstant(ObjectReader reader)
        {
            m_ConditionMode = reader.ReadUInt32();
            m_EventID = reader.ReadUInt32();
            m_EventThreshold = reader.ReadSingle();
            m_ExitTime = reader.ReadSingle();
        }
    }

    public sealed class TransitionConstant
    {
        public ConditionConstant[] m_ConditionConstantArray = Array.Empty<ConditionConstant>();
        public uint m_DestinationState;
        public uint m_FullPathID;
        public uint m_ID;
        public uint m_UserID;
        public float m_TransitionDuration;
        public float m_TransitionOffset;
        public float m_ExitTime;
        public bool m_HasExitTime;
        public bool m_HasFixedDuration;
        public int m_InterruptionSource;
        public bool m_OrderedInterruption;
        public bool m_Atomic;
        public bool m_CanTransitionToSelf;

        internal TransitionConstant() { }

        public TransitionConstant(ObjectReader reader)
        {
            var version = reader.version;

            int numConditions = reader.ReadInt32();
            reader.CheckArrayLength(numConditions);
            m_ConditionConstantArray = new ConditionConstant[numConditions];
            for (int i = 0; i < numConditions; i++)
            {
                m_ConditionConstantArray[i] = new ConditionConstant(reader);
            }

            if (reader.IsTuanjie)
            {
                _ = reader.ReadInt32(); // m_PriorityOrder
            }

            m_DestinationState = reader.ReadUInt32();
            if (version[0] >= 5) //5.0 and up
            {
                m_FullPathID = reader.ReadUInt32();
            }

            m_ID = reader.ReadUInt32();
            m_UserID = reader.ReadUInt32();
            m_TransitionDuration = reader.ReadSingle();
            m_TransitionOffset = reader.ReadSingle();
            if (version[0] >= 5) //5.0 and up
            {
                m_ExitTime = reader.ReadSingle();
                m_HasExitTime = reader.ReadBoolean();
                m_HasFixedDuration = reader.ReadBoolean();
                reader.AlignStream();
                m_InterruptionSource = reader.ReadInt32();
                m_OrderedInterruption = reader.ReadBoolean();
            }
            else
            {
                m_Atomic = reader.ReadBoolean();
            }

            if (version[0] > 4 || (version[0] == 4 && version[1] >= 5)) //4.5 and up
            {
                m_CanTransitionToSelf = reader.ReadBoolean();
            }

            reader.AlignStream();

            if (reader.IsTuanjie)
            {
                _ = reader.ReadInt32(); // m_TransitionBlendMode
                _ = reader.ReadInt32(); // m_PoseBlendCurveMode
                _ = reader.ReadInt32(); // m_RootMotionBlendCurveMode
                int poseKeys = reader.ReadInt32();
                reader.CheckArrayLength(poseKeys);
                reader.Position += (long)poseKeys * 28; // BlendCurveKeyframe (28B)
                int rootKeys = reader.ReadInt32();
                reader.CheckArrayLength(rootKeys);
                reader.Position += (long)rootKeys * 28; // BlendCurveKeyframe (28B)
            }
        }
    }

    public sealed class LeafInfoConstant
    {
        public uint[] m_IDArray = Array.Empty<uint>();
        public uint m_IndexOffset;

        internal LeafInfoConstant() { }

        public LeafInfoConstant(ObjectReader reader)
        {
            m_IDArray = reader.ReadUInt32Array();
            m_IndexOffset = reader.ReadUInt32();
        }
    }

    public sealed class MotionNeighborList
    {
        public uint[] m_NeighborArray = Array.Empty<uint>();

        internal MotionNeighborList() { }

        public MotionNeighborList(ObjectReader reader)
        {
            m_NeighborArray = reader.ReadUInt32Array();
        }
    }

    public sealed class Blend2dDataConstant
    {
        public Vector2[] m_ChildPositionArray = Array.Empty<Vector2>();
        public float[] m_ChildMagnitudeArray = Array.Empty<float>();
        public Vector2[] m_ChildPairVectorArray = Array.Empty<Vector2>();
        public float[] m_ChildPairAvgMagInvArray = Array.Empty<float>();
        public MotionNeighborList[] m_ChildNeighborListArray = Array.Empty<MotionNeighborList>();

        internal Blend2dDataConstant() { }

        public Blend2dDataConstant(ObjectReader reader)
        {
            m_ChildPositionArray = reader.ReadVector2Array();
            m_ChildMagnitudeArray = reader.ReadSingleArray();
            m_ChildPairVectorArray = reader.ReadVector2Array();
            m_ChildPairAvgMagInvArray = reader.ReadSingleArray();

            int numNeighbours = reader.ReadInt32();
            reader.CheckArrayLength(numNeighbours);
            m_ChildNeighborListArray = new MotionNeighborList[numNeighbours];
            for (int i = 0; i < numNeighbours; i++)
            {
                m_ChildNeighborListArray[i] = new MotionNeighborList(reader);
            }
        }
    }

    public sealed class Blend1dDataConstant // wrong labeled
    {
        public float[] m_ChildThresholdArray = Array.Empty<float>();

        internal Blend1dDataConstant() { }

        public Blend1dDataConstant(ObjectReader reader)
        {
            m_ChildThresholdArray = reader.ReadSingleArray();
        }
    }

    public sealed class BlendDirectDataConstant
    {
        public uint[] m_ChildBlendEventIDArray = Array.Empty<uint>();
        public bool m_NormalizedBlendValues;

        internal BlendDirectDataConstant() { }

        public BlendDirectDataConstant(ObjectReader reader)
        {
            m_ChildBlendEventIDArray = reader.ReadUInt32Array();
            m_NormalizedBlendValues = reader.ReadBoolean();
            reader.AlignStream();
        }
    }

    public sealed class BlendTreeNodeConstant
    {
        public uint m_BlendType;
        public uint m_BlendEventID;
        public uint m_BlendEventYID;
        public uint[] m_ChildIndices = Array.Empty<uint>();
        public float[]? m_ChildThresholdArray;
        public Blend1dDataConstant? m_Blend1dData;
        public Blend2dDataConstant? m_Blend2dData;
        public BlendDirectDataConstant? m_BlendDirectData;
        public uint m_ClipID;
        public uint m_ClipIndex;
        public float m_Duration;
        public float m_CycleOffset;
        public bool m_Mirror;

        internal BlendTreeNodeConstant() { }

        public BlendTreeNodeConstant(ObjectReader reader)
        {
            var version = reader.version;

            if (version[0] > 4 || (version[0] == 4 && version[1] >= 1)) //4.1 and up
            {
                m_BlendType = reader.ReadUInt32();
            }
            m_BlendEventID = reader.ReadUInt32();
            if (version[0] > 4 || (version[0] == 4 && version[1] >= 1)) //4.1 and up
            {
                m_BlendEventYID = reader.ReadUInt32();
            }
            m_ChildIndices = reader.ReadUInt32Array();
            if (version[0] < 4 || (version[0] == 4 && version[1] < 1)) //4.1 down
            {
                m_ChildThresholdArray = reader.ReadSingleArray();
            }

            if (version[0] > 4 || (version[0] == 4 && version[1] >= 1)) //4.1 and up
            {
                m_Blend1dData = new Blend1dDataConstant(reader);
                m_Blend2dData = new Blend2dDataConstant(reader);
            }

            if (version[0] >= 5) //5.0 and up
            {
                m_BlendDirectData = new BlendDirectDataConstant(reader);
            }

            m_ClipID = reader.ReadUInt32();
            if (version[0] == 4 && version[1] >= 5) //4.5 - 5.0
            {
                m_ClipIndex = reader.ReadUInt32();
            }

            m_Duration = reader.ReadSingle();

            if (version[0] > 4
                || (version[0] == 4 && version[1] > 1)
                || (version[0] == 4 && version[1] == 1 && version[2] >= 3)) //4.1.3 and up
            {
                m_CycleOffset = reader.ReadSingle();
                m_Mirror = reader.ReadBoolean();
                reader.AlignStream();
            }
        }
    }

    public sealed class BlendTreeConstant
    {
        public BlendTreeNodeConstant[] m_NodeArray = Array.Empty<BlendTreeNodeConstant>();
        public ValueArrayConstant? m_BlendEventArrayConstant;

        internal BlendTreeConstant() { }

        public BlendTreeConstant(ObjectReader reader)
        {
            var version = reader.version;

            int numNodes = reader.ReadInt32();
            reader.CheckArrayLength(numNodes);
            m_NodeArray = new BlendTreeNodeConstant[numNodes];
            for (int i = 0; i < numNodes; i++)
            {
                m_NodeArray[i] = new BlendTreeNodeConstant(reader);
            }

            if (version[0] < 4 || (version[0] == 4 && version[1] < 5)) //4.5 down
            {
                m_BlendEventArrayConstant = new ValueArrayConstant(reader);
            }
        }
    }


    public sealed class StateConstant
    {
        public TransitionConstant[] m_TransitionConstantArray = Array.Empty<TransitionConstant>();
        public int[] m_BlendTreeConstantIndexArray = Array.Empty<int>();
        public LeafInfoConstant[]? m_LeafInfoArray;
        public BlendTreeConstant[] m_BlendTreeConstantArray = Array.Empty<BlendTreeConstant>();
        public uint m_NameID;
        public uint m_PathID;
        public uint m_FullPathID;
        public uint m_TagID;
        public uint m_SpeedParamID;
        public uint m_MirrorParamID;
        public uint m_CycleOffsetParamID;
        public uint m_TimeParamID;
        public float m_Speed;
        public float m_CycleOffset;
        public bool m_IKOnFeet;
        public bool m_WriteDefaultValues;
        public bool m_Loop;
        public bool m_Mirror;

        internal StateConstant() { }

        public StateConstant(ObjectReader reader)
        {
            var version = reader.version;

            int numTransistions = reader.ReadInt32();
            reader.CheckArrayLength(numTransistions);
            m_TransitionConstantArray = new TransitionConstant[numTransistions];
            for (int i = 0; i < numTransistions; i++)
            {
                m_TransitionConstantArray[i] = new TransitionConstant(reader);
            }

            m_BlendTreeConstantIndexArray = reader.ReadInt32Array();

            if (version[0] < 5 || (version[0] == 5 && version[1] < 2)) //5.2 down
            {
                int numInfos = reader.ReadInt32();
                reader.CheckArrayLength(numInfos);
                m_LeafInfoArray = new LeafInfoConstant[numInfos];
                for (int i = 0; i < numInfos; i++)
                {
                    m_LeafInfoArray[i] = new LeafInfoConstant(reader);
                }
            }

            int numBlends = reader.ReadInt32();
            reader.CheckArrayLength(numBlends);
            m_BlendTreeConstantArray = new BlendTreeConstant[numBlends];
            for (int i = 0; i < numBlends; i++)
            {
                m_BlendTreeConstantArray[i] = new BlendTreeConstant(reader);
            }

            m_NameID = reader.ReadUInt32();
            if (version[0] > 4 || (version[0] == 4 && version[1] >= 3)) //4.3 and up
            {
                m_PathID = reader.ReadUInt32();
            }
            if (version[0] >= 5) //5.0 and up
            {
                m_FullPathID = reader.ReadUInt32();
            }

            m_TagID = reader.ReadUInt32();
            if (version[0] > 5 || (version[0] == 5 && version[1] >= 1)) //5.1 and up
            {
                m_SpeedParamID = reader.ReadUInt32();
                m_MirrorParamID = reader.ReadUInt32();
                m_CycleOffsetParamID = reader.ReadUInt32();
            }

            if (version[0] > 2017 || (version[0] == 2017 && version[1] >= 2)) //2017.2 and up
            {
                m_TimeParamID = reader.ReadUInt32();
            }

            m_Speed = reader.ReadSingle();
            if (version[0] > 4 || (version[0] == 4 && version[1] >= 1)) //4.1 and up
            {
                m_CycleOffset = reader.ReadSingle();
            }
            if (reader.IsTuanjie)
            {
                _ = reader.ReadSingle(); // m_OverrideDuration
            }
            m_IKOnFeet = reader.ReadBoolean();
            if (version[0] >= 5) //5.0 and up
            {
                m_WriteDefaultValues = reader.ReadBoolean();
            }

            m_Loop = reader.ReadBoolean();
            if (version[0] > 4 || (version[0] == 4 && version[1] >= 1)) //4.1 and up
            {
                m_Mirror = reader.ReadBoolean();
            }
            if (reader.IsTuanjie)
            {
                _ = reader.ReadBoolean(); // m_UseOverrideDuration
            }

            reader.AlignStream();
        }
    }

    public sealed class SelectorTransitionConstant
    {
        public uint m_Destination;
        public ConditionConstant[] m_ConditionConstantArray = Array.Empty<ConditionConstant>();

        internal SelectorTransitionConstant() { }

        public SelectorTransitionConstant(ObjectReader reader)
        {
            m_Destination = reader.ReadUInt32();

            int numConditions = reader.ReadInt32();
            reader.CheckArrayLength(numConditions);
            m_ConditionConstantArray = new ConditionConstant[numConditions];
            for (int i = 0; i < numConditions; i++)
            {
                m_ConditionConstantArray[i] = new ConditionConstant(reader);
            }
        }
    }

    public sealed class SelectorStateConstant
    {
        public SelectorTransitionConstant[] m_TransitionConstantArray = Array.Empty<SelectorTransitionConstant>();
        public uint m_FullPathID;
        public bool m_isEntry;

        internal SelectorStateConstant() { }

        public SelectorStateConstant(ObjectReader reader)
        {
            int numTransitions = reader.ReadInt32();
            reader.CheckArrayLength(numTransitions);
            m_TransitionConstantArray = new SelectorTransitionConstant[numTransitions];
            for (int i = 0; i < numTransitions; i++)
            {
                m_TransitionConstantArray[i] = new SelectorTransitionConstant(reader);
            }

            m_FullPathID = reader.ReadUInt32();
            m_isEntry = reader.ReadBoolean();
            reader.AlignStream();
        }
    }

    public sealed class StateMachineConstant
    {
        public StateConstant[] m_StateConstantArray = Array.Empty<StateConstant>();
        public TransitionConstant[] m_AnyStateTransitionConstantArray = Array.Empty<TransitionConstant>();
        public SelectorStateConstant[]? m_SelectorStateConstantArray;
        public uint m_DefaultState;
        public uint m_MotionSetCount;

        internal StateMachineConstant() { }

        public StateMachineConstant(ObjectReader reader)
        {
            var version = reader.version;

            int numStates = reader.ReadInt32();
            reader.CheckArrayLength(numStates);
            m_StateConstantArray = new StateConstant[numStates];
            for (int i = 0; i < numStates; i++)
            {
                m_StateConstantArray[i] = new StateConstant(reader);
            }

            int numAnyStates = reader.ReadInt32();
            reader.CheckArrayLength(numAnyStates);
            m_AnyStateTransitionConstantArray = new TransitionConstant[numAnyStates];
            for (int i = 0; i < numAnyStates; i++)
            {
                m_AnyStateTransitionConstantArray[i] = new TransitionConstant(reader);
            }

            if (version[0] >= 5) //5.0 and up
            {
                int numSelectors = reader.ReadInt32();
                reader.CheckArrayLength(numSelectors);
                m_SelectorStateConstantArray = new SelectorStateConstant[numSelectors];
                for (int i = 0; i < numSelectors; i++)
                {
                    m_SelectorStateConstantArray[i] = new SelectorStateConstant(reader);
                }
            }

            m_DefaultState = reader.ReadUInt32();
            m_MotionSetCount = reader.ReadUInt32();
            if (version[0] > 6000 || (version[0] == 6000 && version[1] >= 4)) //6000.4 and up
            {
                var m_EvaluateTransitionsOnStart = reader.ReadBoolean();
                reader.AlignStream();
            }
        }
    }

    public sealed class ValueArray
    {
        public bool[] m_BoolValues = Array.Empty<bool>();
        public int[] m_IntValues = Array.Empty<int>();
        public float[] m_FloatValues = Array.Empty<float>();
        public Vector4[] m_VectorValues = Array.Empty<Vector4>();
        public Vector3[] m_PositionValues = Array.Empty<Vector3>();
        public Vector4[] m_QuaternionValues = Array.Empty<Vector4>();
        public Vector3[] m_ScaleValues = Array.Empty<Vector3>();

        internal ValueArray() { }

        public ValueArray(ObjectReader reader)
        {
            var version = reader.version;

            if (version[0] < 5 || (version[0] == 5 && version[1] < 5)) //5.5 down
            {
                m_BoolValues = reader.ReadBooleanArray();
                reader.AlignStream();
                m_IntValues = reader.ReadInt32Array();
                m_FloatValues = reader.ReadSingleArray();
            }

            if (version[0] < 4 || (version[0] == 4 && version[1] < 3)) //4.3 down
            {
                m_VectorValues = reader.ReadVector4Array();
            }
            else
            {
                int numPosValues = reader.ReadInt32();
                reader.CheckArrayLength(numPosValues);
                m_PositionValues = new Vector3[numPosValues];
                for (int i = 0; i < numPosValues; i++)
                {
                    m_PositionValues[i] = version[0] > 5 || (version[0] == 5 && version[1] >= 4) ? reader.ReadVector3() : (Vector3)reader.ReadVector4(); //5.4 and up
                }

                m_QuaternionValues = reader.ReadVector4Array();

                int numScaleValues = reader.ReadInt32();
                reader.CheckArrayLength(numScaleValues);
                m_ScaleValues = new Vector3[numScaleValues];
                for (int i = 0; i < numScaleValues; i++)
                {
                    m_ScaleValues[i] = version[0] > 5 || (version[0] == 5 && version[1] >= 4) ? reader.ReadVector3() : (Vector3)reader.ReadVector4(); //5.4 and up
                }

                if (version[0] > 5 || (version[0] == 5 && version[1] >= 5)) //5.5 and up
                {
                    m_FloatValues = reader.ReadSingleArray();
                    m_IntValues = reader.ReadInt32Array();
                    m_BoolValues = reader.ReadBooleanArray();
                    reader.AlignStream();

                    if (version[0] > 6000 || (version[0] == 6000 && version[1] >= 3)) //6000.3 and up
                    {
                        if (version[0] > 6000 || (version[0] == 6000 && version[1] >= 5)) //6000.5 and up: EntityId is 64-bit
                        {
                            var m_EntityIdValues = reader.ReadInt64Array();
                        }
                        else
                        {
                            var m_EntityIdValues = reader.ReadInt32Array();
                        }
                    }
                }
            }
        }
    }

    public sealed class StateKey
    {
        public uint m_StateID;
        public int m_LayerIndex;

        internal StateKey() { }

        public StateKey(ObjectReader reader)
        {
            m_StateID = reader.ReadUInt32();
            m_LayerIndex = reader.ReadInt32();
        }
    }

    public sealed class StateRange
    {
        public uint m_StartIndex;
        public uint m_Count;

        internal StateRange() { }

        public StateRange(ObjectReader reader)
        {
            m_StartIndex = reader.ReadUInt32();
            m_Count = reader.ReadUInt32();
        }
    }

    public sealed class StateMachineBehaviourVectorDescription
    {
        public KeyValuePair<StateKey, StateRange>[] m_StateMachineBehaviourRanges = Array.Empty<KeyValuePair<StateKey, StateRange>>();
        public uint[] m_StateMachineBehaviourIndices = Array.Empty<uint>();

        internal StateMachineBehaviourVectorDescription() { }

        public StateMachineBehaviourVectorDescription(ObjectReader reader)
        {
            int numRanges = reader.ReadInt32();
            reader.CheckArrayLength(numRanges);
            m_StateMachineBehaviourRanges = new KeyValuePair<StateKey, StateRange>[numRanges];
            for (int i = 0; i < numRanges; i++)
            {
                m_StateMachineBehaviourRanges[i] = new KeyValuePair<StateKey, StateRange>(new StateKey(reader), new StateRange(reader));
            }
            m_StateMachineBehaviourIndices = reader.ReadUInt32Array();
        }
    }

    public sealed class ControllerConstant
    {
        public LayerConstant[] m_LayerArray = Array.Empty<LayerConstant>();
        public StateMachineConstant[] m_StateMachineArray = Array.Empty<StateMachineConstant>();
        public ValueArrayConstant m_Values = new();
        public ValueArray m_DefaultValues = new();

        internal ControllerConstant() { }

        public ControllerConstant(ObjectReader reader)
        {
            int numLayers = reader.ReadInt32();
            reader.CheckArrayLength(numLayers);
            m_LayerArray = new LayerConstant[numLayers];
            for (int i = 0; i < numLayers; i++)
            {
                m_LayerArray[i] = new LayerConstant(reader);
            }

            int numStates = reader.ReadInt32();
            reader.CheckArrayLength(numStates);
            m_StateMachineArray = new StateMachineConstant[numStates];
            for (int i = 0; i < numStates; i++)
            {
                m_StateMachineArray[i] = new StateMachineConstant(reader);
            }

            m_Values = new ValueArrayConstant(reader);
            m_DefaultValues = new ValueArray(reader);
        }
    }

    public sealed class AnimatorController : RuntimeAnimatorController
    {
        public uint m_ControllerSize;
        public ControllerConstant m_Controller;
        public KeyValuePair<uint, string>[] m_TOS;
        public PPtr<AnimationClip>[] m_AnimationClips;
        public StateMachineBehaviourVectorDescription? m_StateMachineBehaviourVectorDescription;
        public PPtr<MonoBehaviour>[] m_StateMachineBehaviours = Array.Empty<PPtr<MonoBehaviour>>();
        public bool m_MultiThreadedStateMachine;

        public AnimatorController(ObjectReader reader) : base(reader)
        {
            if (!reader.IsTuanjie)
            {
                var resolvedTypeTree = TypeTreeLayoutHelper.ResolveTypeTree(reader);
                if (TypeTreeLayoutHelper.HasCustomAnimatorControllerLayout(resolvedTypeTree))
                {
                    m_Controller = new ControllerConstant();
                    m_TOS = Array.Empty<KeyValuePair<uint, string>>();
                    m_AnimationClips = Array.Empty<PPtr<AnimationClip>>();
                    ReadFromTypeTree(reader, resolvedTypeTree!);
                    return;
                }
            }

            if (version[0] > 6000 || (version[0] == 6000 && version[1] >= 4)) //6000.4 and up
            {
                var m_ControllerFlags = reader.ReadUInt32();
            }
            m_ControllerSize = reader.ReadUInt32();
            m_Controller = new ControllerConstant(reader);

            int tosSize = reader.ReadInt32();
            reader.CheckArrayLength(tosSize);
            m_TOS = new KeyValuePair<uint, string>[tosSize];
            for (int i = 0; i < tosSize; i++)
            {
                m_TOS[i] = new KeyValuePair<uint, string>(reader.ReadUInt32(), reader.ReadAlignedString());
            }

            int numClips = reader.ReadInt32();
            reader.CheckArrayLength(numClips);
            m_AnimationClips = new PPtr<AnimationClip>[numClips];
            for (int i = 0; i < numClips; i++)
            {
                m_AnimationClips[i] = new PPtr<AnimationClip>(reader);
            }

            if (version[0] >= 5) //5.0 and up
            {
                m_StateMachineBehaviourVectorDescription = new StateMachineBehaviourVectorDescription(reader);
                int numBehaviours = reader.ReadInt32();
                reader.CheckArrayLength(numBehaviours);
                m_StateMachineBehaviours = new PPtr<MonoBehaviour>[numBehaviours];
                for (int i = 0; i < numBehaviours; i++)
                {
                    m_StateMachineBehaviours[i] = new PPtr<MonoBehaviour>(reader);
                }

                if (version[0] > 5 || (version[0] == 5 && version[1] >= 4)) //5.4 and up
                {
                    m_MultiThreadedStateMachine = reader.ReadBoolean();
                    reader.AlignStream();
                }
            }
        }

        private void ReadFromTypeTree(ObjectReader reader, TypeTree typeTree)
        {
            reader.Reset();
            var nodes = typeTree.m_Nodes;
            var nextSibling = TypeTreeLayoutHelper.GetNextSiblingTable(nodes);

            for (int i = 1; i < nodes.Count; i++)
            {
                switch (nodes[i].m_Name)
                {
                    case "m_Name":
                        m_Name = TypeTreeLayoutHelper.ReadString(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_ControllerSize":
                        m_ControllerSize = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_Controller":
                        m_Controller = ReadControllerConstantFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_TOS":
                        m_TOS = TypeTreeLayoutHelper.ReadUIntStringPairArray(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_TOSData":
                        if (IsUIntStringPairCollection(nodes, nextSibling, i))
                        {
                            var tos = TypeTreeLayoutHelper.ReadUIntStringPairArray(nodes, nextSibling, reader, ref i);
                            if (tos.Length > 0 || m_TOS.Length == 0)
                            {
                                m_TOS = tos;
                            }
                        }
                        else if (IsStringCollection(nodes, nextSibling, i))
                        {
                            var names = TypeTreeLayoutHelper.ReadStringArray(nodes, nextSibling, reader, ref i);
                            if (names.Length > 0 || m_TOS.Length == 0)
                            {
                                m_TOS = BuildTosFromStringList(names);
                            }
                        }
                        else
                        {
                            TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        }
                        break;
                    case "m_AnimationClips":
                        m_AnimationClips = TypeTreeLayoutHelper.ReadPPtrArray<AnimationClip>(nodes, nextSibling, reader, ref i, assetsFile);
                        break;
                    case "m_StateMachineBehaviourVectorDescription":
                        m_StateMachineBehaviourVectorDescription = ReadStateMachineBehaviourVectorDescriptionFromTypeTree(nodes, nextSibling, reader, ref i);
                        break;
                    case "m_StateMachineBehaviours":
                        m_StateMachineBehaviours = TypeTreeLayoutHelper.ReadPPtrArray<MonoBehaviour>(nodes, nextSibling, reader, ref i, assetsFile);
                        break;
                    case "m_MultiThreadedStateMachine":
                        m_MultiThreadedStateMachine = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref i);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        break;
                }
            }
        }

        private static bool IsUIntStringPairCollection(List<TypeTreeNode> nodes, int[] nextSibling, int fieldIndex)
        {
            if (!TypeTreeLayoutHelper.TryGetArrayElementNode(nodes, nextSibling, fieldIndex, out _, out int elemIdx))
            {
                return false;
            }
            int firstIdx = TypeTreeLayoutHelper.FindDirectChild(nodes, nextSibling, elemIdx, "first");
            int secondIdx = TypeTreeLayoutHelper.FindDirectChild(nodes, nextSibling, elemIdx, "second");
            return firstIdx >= 0
                && secondIdx >= 0
                && nodes[firstIdx].m_Type is "unsigned int" or "UInt32" or "int" or "SInt32"
                && nodes[secondIdx].m_Type == "string";
        }

        private static bool IsStringCollection(List<TypeTreeNode> nodes, int[] nextSibling, int fieldIndex)
        {
            return TypeTreeLayoutHelper.TryGetArrayElementNode(nodes, nextSibling, fieldIndex, out _, out int elemIdx)
                && nodes[elemIdx].m_Type == "string";
        }

        private static KeyValuePair<uint, string>[] BuildTosFromStringList(string[] names)
        {
            if (names.Length == 0)
            {
                return Array.Empty<KeyValuePair<uint, string>>();
            }

            var result = new KeyValuePair<uint, string>[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                string name = names[i] ?? string.Empty;
                result[i] = new KeyValuePair<uint, string>(ComputeAnimatorStringHash(name), name);
            }
            return result;
        }

        private static uint ComputeAnimatorStringHash(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 0u;
            }
            var crc = new SevenZip.CRC();
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            crc.Update(bytes, 0, (uint)bytes.Length);
            return crc.GetDigest();
        }

        private static ControllerConstant ReadControllerConstantFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            int unwrapped = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, index);
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrapped]);
            int cStart = unwrapped + 1;
            int cEnd = nextSibling[unwrapped];
            index = nextSibling[index] - 1;

            var cc = new ControllerConstant();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_LayerArray":
                        cc.m_LayerArray = TypeTreeLayoutHelper.ReadArray(
                            nodes, nextSibling, reader, ref c,
                            elemIdx => ReadLayerConstantFromTypeTree(nodes, nextSibling, reader, elemIdx),
                            minElementBytes: 24, depth: 2);
                        break;
                    case "m_StateMachineArray":
                        cc.m_StateMachineArray = TypeTreeLayoutHelper.ReadArray(
                            nodes, nextSibling, reader, ref c,
                            elemIdx => ReadStateMachineConstantFromTypeTree(nodes, nextSibling, reader, elemIdx),
                            minElementBytes: 16, depth: 2);
                        break;
                    case "m_Values":
                        cc.m_Values = AnimationClip.ReadValueArrayConstantFromTypeTree(nodes, nextSibling, reader, ref c, depth: 2);
                        break;
                    case "m_DefaultValues":
                        cc.m_DefaultValues = ReadValueArrayFromTypeTree(nodes, nextSibling, reader, ref c);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 2);
                        break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return cc;
        }

        private static LayerConstant ReadLayerConstantFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, int elemIdx)
        {
            int unwrapped = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, elemIdx);
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrapped]);
            int cStart = unwrapped + 1;
            int cEnd = nextSibling[unwrapped];
            var layer = new LayerConstant();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_StateMachineIndex": layer.m_StateMachineIndex = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_StateMachineMotionSetIndex": layer.m_StateMachineMotionSetIndex = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_BodyMask": layer.m_BodyMask = ReadHumanPoseMaskFromTypeTree(nodes, nextSibling, reader, ref c); break;
                    case "m_SkeletonMask": layer.m_SkeletonMask = ReadSkeletonMaskFromTypeTree(nodes, nextSibling, reader, ref c); break;
                    case "m_Binding": layer.m_Binding = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_LayerBlendingMode": layer.m_LayerBlendingMode = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_DefaultWeight": layer.m_DefaultWeight = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_IKPass": layer.m_IKPass = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_SyncedLayerAffectsTiming": layer.m_SyncedLayerAffectsTiming = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 4); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 4); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return layer;
        }

        private static HumanPoseMask ReadHumanPoseMaskFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int cStart = index + 1;
            int cEnd = nextSibling[index];
            index = cEnd - 1;
            var m = new HumanPoseMask();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "word0": m.word0 = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "word1": m.word1 = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "word2": m.word2 = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 5); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 5); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return m;
        }

        private static SkeletonMask ReadSkeletonMaskFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            int unwrapped = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, index);
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrapped]);
            int cStart = unwrapped + 1;
            int cEnd = nextSibling[unwrapped];
            index = nextSibling[index] - 1;
            var sm = new SkeletonMask();
            for (int c = cStart; c < cEnd; c++)
            {
                if (nodes[c].m_Name == "m_Data")
                {
                    sm.m_Data = TypeTreeLayoutHelper.ReadArray(
                        nodes, nextSibling, reader, ref c,
                        elemIdx =>
                        {
                            bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                            int eStart = elemIdx + 1;
                            int eEnd = nextSibling[elemIdx];
                            var el = new SkeletonMaskElement();
                            for (int e = eStart; e < eEnd; e++)
                            {
                                switch (nodes[e].m_Name)
                                {
                                    case "m_PathHash": el.m_PathHash = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref e, depth: 7); break;
                                    case "m_Weight": el.m_Weight = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref e, depth: 7); break;
                                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref e, depth: 7); break;
                                }
                            }
                            if (eAlign) reader.AlignStream();
                            return el;
                        },
                        minElementBytes: 8, depth: 5);
                }
                else
                {
                    TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 5);
                }
            }
            if (outerAlign) reader.AlignStream();
            return sm;
        }

        private static StateMachineConstant ReadStateMachineConstantFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, int elemIdx)
        {
            int unwrapped = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, elemIdx);
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrapped]);
            int cStart = unwrapped + 1;
            int cEnd = nextSibling[unwrapped];
            var sm = new StateMachineConstant();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_StateConstantArray":
                        sm.m_StateConstantArray = TypeTreeLayoutHelper.ReadArray(
                            nodes, nextSibling, reader, ref c,
                            stIdx => ReadStateConstantFromTypeTree(nodes, nextSibling, reader, stIdx),
                            minElementBytes: 24, depth: 4);
                        break;
                    case "m_AnyStateTransitionConstantArray":
                        sm.m_AnyStateTransitionConstantArray = TypeTreeLayoutHelper.ReadArray(
                            nodes, nextSibling, reader, ref c,
                            trIdx => ReadTransitionConstantFromTypeTree(nodes, nextSibling, reader, trIdx, depth: 5),
                            minElementBytes: 24, depth: 4);
                        break;
                    case "m_SelectorStateConstantArray":
                        sm.m_SelectorStateConstantArray = TypeTreeLayoutHelper.ReadArray(
                            nodes, nextSibling, reader, ref c,
                            selIdx => ReadSelectorStateConstantFromTypeTree(nodes, nextSibling, reader, selIdx),
                            minElementBytes: 8, depth: 4);
                        break;
                    case "m_DefaultState": sm.m_DefaultState = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    case "m_MotionSetCount": sm.m_MotionSetCount = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 4); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 4); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return sm;
        }

        private static ConditionConstant ReadConditionConstantFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, int elemIdx, int depth)
        {
            int unwrapped = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, elemIdx);
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrapped]);
            int cStart = unwrapped + 1;
            int cEnd = nextSibling[unwrapped];
            var cond = new ConditionConstant();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_ConditionMode": cond.m_ConditionMode = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_EventID": cond.m_EventID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_EventThreshold": cond.m_EventThreshold = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_ExitTime": cond.m_ExitTime = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth + 1); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth + 1); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return cond;
        }

        private static TransitionConstant ReadTransitionConstantFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, int elemIdx, int depth)
        {
            int unwrapped = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, elemIdx);
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrapped]);
            int cStart = unwrapped + 1;
            int cEnd = nextSibling[unwrapped];
            var tr = new TransitionConstant();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_ConditionConstantArray":
                        tr.m_ConditionConstantArray = TypeTreeLayoutHelper.ReadArray(
                            nodes, nextSibling, reader, ref c,
                            condIdx => ReadConditionConstantFromTypeTree(nodes, nextSibling, reader, condIdx, depth + 2),
                            minElementBytes: 16, depth: depth + 1);
                        break;
                    case "m_DestinationState": tr.m_DestinationState = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_FullPathID": tr.m_FullPathID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_ID": tr.m_ID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_UserID": tr.m_UserID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_TransitionDuration": tr.m_TransitionDuration = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_TransitionOffset": tr.m_TransitionOffset = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_ExitTime": tr.m_ExitTime = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_HasExitTime": tr.m_HasExitTime = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_HasFixedDuration": tr.m_HasFixedDuration = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_InterruptionSource": tr.m_InterruptionSource = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_OrderedInterruption": tr.m_OrderedInterruption = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_Atomic": tr.m_Atomic = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth + 1); break;
                    case "m_CanTransitionToSelf": tr.m_CanTransitionToSelf = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth + 1); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth + 1); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return tr;
        }

        private static StateConstant ReadStateConstantFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, int elemIdx)
        {
            int unwrapped = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, elemIdx);
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrapped]);
            int cStart = unwrapped + 1;
            int cEnd = nextSibling[unwrapped];
            var st = new StateConstant();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_TransitionConstantArray":
                        st.m_TransitionConstantArray = TypeTreeLayoutHelper.ReadArray(
                            nodes, nextSibling, reader, ref c,
                            trIdx => ReadTransitionConstantFromTypeTree(nodes, nextSibling, reader, trIdx, depth: 6),
                            minElementBytes: 24, depth: 5);
                        break;
                    case "m_BlendTreeConstantIndexArray": st.m_BlendTreeConstantIndexArray = TypeTreeLayoutHelper.ReadInt32Array(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "m_LeafInfoArray":
                        st.m_LeafInfoArray = TypeTreeLayoutHelper.ReadArray(
                            nodes, nextSibling, reader, ref c,
                            leafIdx =>
                            {
                                bool lAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[leafIdx]);
                                int lStart = leafIdx + 1;
                                int lEnd = nextSibling[leafIdx];
                                var li = new LeafInfoConstant();
                                for (int l = lStart; l < lEnd; l++)
                                {
                                    switch (nodes[l].m_Name)
                                    {
                                        case "m_IDArray": li.m_IDArray = TypeTreeLayoutHelper.ReadUInt32Array(nodes, nextSibling, reader, ref l, depth: 7); break;
                                        case "m_IndexOffset": li.m_IndexOffset = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref l, depth: 7); break;
                                        default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref l, depth: 7); break;
                                    }
                                }
                                if (lAlign) reader.AlignStream();
                                return li;
                            },
                            minElementBytes: 8, depth: 5);
                        break;
                    case "m_BlendTreeConstantArray":
                        st.m_BlendTreeConstantArray = TypeTreeLayoutHelper.ReadArray(
                            nodes, nextSibling, reader, ref c,
                            btIdx => ReadBlendTreeConstantFromTypeTree(nodes, nextSibling, reader, btIdx),
                            minElementBytes: 4, depth: 5);
                        break;
                    case "m_NameID": st.m_NameID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "m_PathID": st.m_PathID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "m_FullPathID": st.m_FullPathID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "m_TagID": st.m_TagID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "m_SpeedParamID": st.m_SpeedParamID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "m_MirrorParamID": st.m_MirrorParamID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "m_CycleOffsetParamID": st.m_CycleOffsetParamID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "m_TimeParamID": st.m_TimeParamID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "m_Speed": st.m_Speed = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "m_CycleOffset": st.m_CycleOffset = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "m_IKOnFeet": st.m_IKOnFeet = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "m_WriteDefaultValues": st.m_WriteDefaultValues = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "m_Loop": st.m_Loop = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "m_Mirror": st.m_Mirror = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 5); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 5); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return st;
        }

        private static BlendTreeConstant ReadBlendTreeConstantFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, int elemIdx)
        {
            int unwrapped = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, elemIdx);
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrapped]);
            int cStart = unwrapped + 1;
            int cEnd = nextSibling[unwrapped];
            var bt = new BlendTreeConstant();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_NodeArray":
                        bt.m_NodeArray = TypeTreeLayoutHelper.ReadArray(
                            nodes, nextSibling, reader, ref c,
                            nIdx => ReadBlendTreeNodeConstantFromTypeTree(nodes, nextSibling, reader, nIdx),
                            minElementBytes: 16, depth: 6);
                        break;
                    case "m_BlendEventArrayConstant":
                        bt.m_BlendEventArrayConstant = AnimationClip.ReadValueArrayConstantFromTypeTree(nodes, nextSibling, reader, ref c, depth: 6);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 6);
                        break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return bt;
        }

        private static BlendTreeNodeConstant ReadBlendTreeNodeConstantFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, int elemIdx)
        {
            int unwrapped = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, elemIdx);
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrapped]);
            int cStart = unwrapped + 1;
            int cEnd = nextSibling[unwrapped];
            var n = new BlendTreeNodeConstant();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_BlendType": n.m_BlendType = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 7); break;
                    case "m_BlendEventID": n.m_BlendEventID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 7); break;
                    case "m_BlendEventYID": n.m_BlendEventYID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 7); break;
                    case "m_ChildIndices": n.m_ChildIndices = TypeTreeLayoutHelper.ReadUInt32Array(nodes, nextSibling, reader, ref c, depth: 7); break;
                    case "m_ChildThresholdArray": n.m_ChildThresholdArray = TypeTreeLayoutHelper.ReadSingleArray(nodes, nextSibling, reader, ref c, depth: 7); break;
                    case "m_Blend1dData": n.m_Blend1dData = ReadBlend1dDataFromTypeTree(nodes, nextSibling, reader, ref c); break;
                    case "m_Blend2dData": n.m_Blend2dData = ReadBlend2dDataFromTypeTree(nodes, nextSibling, reader, ref c); break;
                    case "m_BlendDirectData": n.m_BlendDirectData = ReadBlendDirectDataFromTypeTree(nodes, nextSibling, reader, ref c); break;
                    case "m_ClipID": n.m_ClipID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 7); break;
                    case "m_ClipIndex": n.m_ClipIndex = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 7); break;
                    case "m_Duration": n.m_Duration = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 7); break;
                    case "m_CycleOffset": n.m_CycleOffset = TypeTreeLayoutHelper.ReadSingle(nodes, nextSibling, reader, ref c, depth: 7); break;
                    case "m_Mirror": n.m_Mirror = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 7); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 7); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return n;
        }

        private static Blend1dDataConstant ReadBlend1dDataFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            int unwrapped = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, index);
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrapped]);
            int cStart = unwrapped + 1;
            int cEnd = nextSibling[unwrapped];
            index = nextSibling[index] - 1;
            var d = new Blend1dDataConstant();
            for (int c = cStart; c < cEnd; c++)
            {
                if (nodes[c].m_Name == "m_ChildThresholdArray")
                    d.m_ChildThresholdArray = TypeTreeLayoutHelper.ReadSingleArray(nodes, nextSibling, reader, ref c, depth: 8);
                else
                    TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 8);
            }
            if (outerAlign) reader.AlignStream();
            return d;
        }

        private static Blend2dDataConstant ReadBlend2dDataFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            int unwrapped = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, index);
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrapped]);
            int cStart = unwrapped + 1;
            int cEnd = nextSibling[unwrapped];
            index = nextSibling[index] - 1;
            var d = new Blend2dDataConstant();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_ChildPositionArray": d.m_ChildPositionArray = TypeTreeLayoutHelper.ReadVector2Array(nodes, nextSibling, reader, ref c, depth: 8); break;
                    case "m_ChildMagnitudeArray": d.m_ChildMagnitudeArray = TypeTreeLayoutHelper.ReadSingleArray(nodes, nextSibling, reader, ref c, depth: 8); break;
                    case "m_ChildPairVectorArray": d.m_ChildPairVectorArray = TypeTreeLayoutHelper.ReadVector2Array(nodes, nextSibling, reader, ref c, depth: 8); break;
                    case "m_ChildPairAvgMagInvArray": d.m_ChildPairAvgMagInvArray = TypeTreeLayoutHelper.ReadSingleArray(nodes, nextSibling, reader, ref c, depth: 8); break;
                    case "m_ChildNeighborListArray":
                        d.m_ChildNeighborListArray = TypeTreeLayoutHelper.ReadArray(
                            nodes, nextSibling, reader, ref c,
                            elemIdx =>
                            {
                                bool eAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]);
                                int nStart = elemIdx + 1;
                                int nEnd = nextSibling[elemIdx];
                                var nl = new MotionNeighborList();
                                for (int n = nStart; n < nEnd; n++)
                                {
                                    if (nodes[n].m_Name == "m_NeighborArray")
                                        nl.m_NeighborArray = TypeTreeLayoutHelper.ReadUInt32Array(nodes, nextSibling, reader, ref n, depth: 10);
                                    else
                                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref n, depth: 10);
                                }
                                if (eAlign) reader.AlignStream();
                                return nl;
                            },
                            minElementBytes: 4, depth: 8);
                        break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 8); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return d;
        }

        private static BlendDirectDataConstant ReadBlendDirectDataFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            int unwrapped = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, index);
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrapped]);
            int cStart = unwrapped + 1;
            int cEnd = nextSibling[unwrapped];
            index = nextSibling[index] - 1;
            var d = new BlendDirectDataConstant();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_ChildBlendEventIDArray": d.m_ChildBlendEventIDArray = TypeTreeLayoutHelper.ReadUInt32Array(nodes, nextSibling, reader, ref c, depth: 8); break;
                    case "m_NormalizedBlendValues": d.m_NormalizedBlendValues = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 8); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 8); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return d;
        }

        private static SelectorStateConstant ReadSelectorStateConstantFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, int elemIdx)
        {
            int unwrapped = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, elemIdx);
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[elemIdx]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrapped]);
            int cStart = unwrapped + 1;
            int cEnd = nextSibling[unwrapped];
            var sel = new SelectorStateConstant();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_TransitionConstantArray":
                        sel.m_TransitionConstantArray = TypeTreeLayoutHelper.ReadArray(
                            nodes, nextSibling, reader, ref c,
                            trIdx =>
                            {
                                int unwrappedTr = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, trIdx);
                                bool tAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[trIdx]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrappedTr]);
                                int tStart = unwrappedTr + 1;
                                int tEnd = nextSibling[unwrappedTr];
                                var st = new SelectorTransitionConstant();
                                for (int t = tStart; t < tEnd; t++)
                                {
                                    switch (nodes[t].m_Name)
                                    {
                                        case "m_Destination": st.m_Destination = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref t, depth: 7); break;
                                        case "m_ConditionConstantArray":
                                            st.m_ConditionConstantArray = TypeTreeLayoutHelper.ReadArray(
                                                nodes, nextSibling, reader, ref t,
                                                condIdx => ReadConditionConstantFromTypeTree(nodes, nextSibling, reader, condIdx, depth: 8),
                                                minElementBytes: 16, depth: 7);
                                            break;
                                        default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref t, depth: 7); break;
                                    }
                                }
                                if (tAlign) reader.AlignStream();
                                return st;
                            },
                            minElementBytes: 8, depth: 5);
                        break;
                    case "m_FullPathID": sel.m_FullPathID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref c, depth: 5); break;
                    case "m_isEntry": sel.m_isEntry = TypeTreeLayoutHelper.ReadBoolean(nodes, nextSibling, reader, ref c, depth: 5); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 5); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return sel;
        }

        private static ValueArray ReadValueArrayFromTypeTree(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            int unwrapped = TypeTreeLayoutHelper.UnwrapOffsetPtr(nodes, nextSibling, index);
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]) || TypeTreeLayoutHelper.ShouldAlign(nodes[unwrapped]);
            int cStart = unwrapped + 1;
            int cEnd = nextSibling[unwrapped];
            index = nextSibling[index] - 1;
            var va = new ValueArray();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_BoolValues": va.m_BoolValues = TypeTreeLayoutHelper.ReadBooleanArray(nodes, nextSibling, reader, ref c, depth: 3); break;
                    case "m_IntValues": va.m_IntValues = TypeTreeLayoutHelper.ReadInt32Array(nodes, nextSibling, reader, ref c, depth: 3); break;
                    case "m_FloatValues": va.m_FloatValues = TypeTreeLayoutHelper.ReadSingleArray(nodes, nextSibling, reader, ref c, depth: 3); break;
                    case "m_VectorValues": va.m_VectorValues = TypeTreeLayoutHelper.ReadVector4Array(nodes, nextSibling, reader, ref c, depth: 3); break;
                    case "m_PositionValues": va.m_PositionValues = TypeTreeLayoutHelper.ReadVector3Array(nodes, nextSibling, reader, ref c, depth: 3); break;
                    case "m_QuaternionValues": va.m_QuaternionValues = TypeTreeLayoutHelper.ReadVector4Array(nodes, nextSibling, reader, ref c, depth: 3); break;
                    case "m_ScaleValues": va.m_ScaleValues = TypeTreeLayoutHelper.ReadVector3Array(nodes, nextSibling, reader, ref c, depth: 3); break;
                    default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 3); break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return va;
        }

        private static StateMachineBehaviourVectorDescription ReadStateMachineBehaviourVectorDescriptionFromTypeTree(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index)
        {
            bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[index]);
            int cStart = index + 1;
            int cEnd = nextSibling[index];
            index = cEnd - 1;
            var desc = new StateMachineBehaviourVectorDescription();
            for (int c = cStart; c < cEnd; c++)
            {
                switch (nodes[c].m_Name)
                {
                    case "m_StateMachineBehaviourRanges":
                        desc.m_StateMachineBehaviourRanges = TypeTreeLayoutHelper.ReadArray(
                            nodes, nextSibling, reader, ref c,
                            pairIdx =>
                            {
                                bool pAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[pairIdx]);
                                int pStart = pairIdx + 1;
                                int pEnd = nextSibling[pairIdx];
                                var key = new StateKey();
                                var range = new StateRange();
                                for (int p = pStart; p < pEnd; p++)
                                {
                                    if (nodes[p].m_Name == "first")
                                    {
                                        bool kAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[p]);
                                        int kStart = p + 1;
                                        int kEnd = nextSibling[p];
                                        p = kEnd - 1;
                                        for (int k = kStart; k < kEnd; k++)
                                        {
                                            switch (nodes[k].m_Name)
                                            {
                                                case "m_StateID": key.m_StateID = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref k, depth: 5); break;
                                                case "m_LayerIndex": key.m_LayerIndex = TypeTreeLayoutHelper.ReadInt32(nodes, nextSibling, reader, ref k, depth: 5); break;
                                                default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref k, depth: 5); break;
                                            }
                                        }
                                        if (kAlign) reader.AlignStream();
                                    }
                                    else if (nodes[p].m_Name == "second")
                                    {
                                        bool rAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[p]);
                                        int rStart = p + 1;
                                        int rEnd = nextSibling[p];
                                        p = rEnd - 1;
                                        for (int r = rStart; r < rEnd; r++)
                                        {
                                            switch (nodes[r].m_Name)
                                            {
                                                case "m_StartIndex": range.m_StartIndex = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref r, depth: 5); break;
                                                case "m_Count": range.m_Count = TypeTreeLayoutHelper.ReadUInt32(nodes, nextSibling, reader, ref r, depth: 5); break;
                                                default: TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref r, depth: 5); break;
                                            }
                                        }
                                        if (rAlign) reader.AlignStream();
                                    }
                                    else
                                    {
                                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref p, depth: 4);
                                    }
                                }
                                if (pAlign) reader.AlignStream();
                                return new KeyValuePair<StateKey, StateRange>(key, range);
                            },
                            minElementBytes: 16, depth: 2);
                        break;
                    case "m_StateMachineBehaviourIndices":
                        desc.m_StateMachineBehaviourIndices = TypeTreeLayoutHelper.ReadUInt32Array(nodes, nextSibling, reader, ref c, depth: 2);
                        break;
                    default:
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, reader, ref c, depth: 2);
                        break;
                }
            }
            if (outerAlign) reader.AlignStream();
            return desc;
        }
    }
}
