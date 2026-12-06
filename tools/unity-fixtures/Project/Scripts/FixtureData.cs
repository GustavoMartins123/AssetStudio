using UnityEngine;

public class FixtureData : ScriptableObject
{
    public int[] numbers = { 5, 6, 7 };
    public string title = "fixture data";
#if UNITY_2019_3_OR_NEWER
    [SerializeReference] public IFixtureShape single;
#endif
    public AnimationCurve curve = AnimationCurve.EaseInOut(0, 0, 1, 1);
}
