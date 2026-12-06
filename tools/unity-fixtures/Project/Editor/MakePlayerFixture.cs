using System.IO;
using UnityEditor;
#if UNITY_2021_2_OR_NEWER
using UnityEditor.Build;
#endif
using UnityEditor.SceneManagement;
using UnityEngine;

public static class MakePlayerFixture
{
    const string ScenePath = "Assets/Fixture/FixtureScene.unity";

    static void PrepareScene()
    {
        Directory.CreateDirectory("Assets/Resources");
        if (!File.Exists("Assets/Resources/res_notes.txt"))
        {
            File.WriteAllText("Assets/Resources/res_notes.txt", "resource text asset\n");
            AssetDatabase.CopyAsset("Assets/Fixture/Textures/tex_rgba32.png", "Assets/Resources/res_tex.png");
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        }
        var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Fixture/Prefabs/FixtureRoot.prefab");
        var inst = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
        inst.transform.position = new Vector3(0, 1, 5);
        var extra = new GameObject("SceneOnly");
        extra.AddComponent<FixtureBehaviour>().text = "scene instance";
        var audio = extra.AddComponent<AudioSource>();
        audio.clip = AssetDatabase.LoadAssetAtPath<AudioClip>("Assets/Fixture/Audio/sine_pcm.wav");
        EditorSceneManager.SaveScene(scene, ScenePath);
        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
    }

    static void Build(ScriptingImplementation backend, string folder)
    {
        PrepareScene();
#if UNITY_2021_2_OR_NEWER
        PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, backend);
#else
        PlayerSettings.SetScriptingBackend(BuildTargetGroup.Standalone, backend);
#endif
        var options = new BuildPlayerOptions
        {
            scenes = new[] { ScenePath },
            target = BuildTarget.StandaloneWindows64,
            locationPathName = string.Format("Out/{0}/FixtureGame.exe", folder),
            options = BuildOptions.None,
        };
#if UNITY_2018_1_OR_NEWER
        var report = BuildPipeline.BuildPlayer(options);
        Debug.Log(string.Format("FIXTURE_PLAYER {0} {1} {2} bytes errors={3}", folder, report.summary.result, report.summary.totalSize, report.summary.totalErrors));
#else
        var error = BuildPipeline.BuildPlayer(options);
        Debug.Log(string.Format("FIXTURE_PLAYER {0} {1}", folder, string.IsNullOrEmpty(error) ? "Succeeded" : error));
#endif
    }

    public static void BuildMono()
    {
        Build(ScriptingImplementation.Mono2x, "Player-Mono");
    }

    public static void BuildIl2Cpp()
    {
        Build(ScriptingImplementation.IL2CPP, "Player-IL2CPP");
    }
}
