using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>Batchmode entry point: StandaloneWindows64 + IL2CPP player build of the DIM probe.</summary>
public static class BuildIl2Cpp
{
    const string ScenePath = "Assets/Scenes/Probe.unity";
    const string OutputPath = "C:/Projects/DS/DS_RPC/artifacts/production-audit/il2cpp-contract/Build/DRPC.Il2CppProbe.exe";

    public static void Build()
    {
        if (!File.Exists(ScenePath))
        {
            Directory.CreateDirectory("Assets/Scenes");
            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            EditorSceneManager.SaveScene(scene, ScenePath);
        }

        // The Windows x64 player IL2CPP variation is not installed in this editor; the Server subtarget
        // IL2CPP variation is, and it runs the same IL2CPP runtime for this headless probe.
        EditorUserBuildSettings.standaloneBuildSubtarget = StandaloneBuildSubtarget.Server;
        PlayerSettings.SetScriptingBackend(NamedBuildTarget.Server, ScriptingImplementation.IL2CPP);
        Directory.CreateDirectory(Path.GetDirectoryName(OutputPath));

        BuildReport report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = new[] { ScenePath },
            locationPathName = OutputPath,
            target = BuildTarget.StandaloneWindows64,
            subtarget = (int)StandaloneBuildSubtarget.Server,
            options = BuildOptions.None,
        });

        Debug.Log("BUILD_RESULT: " + report.summary.result
            + " errors=" + report.summary.totalErrors
            + " output=" + report.summary.outputPath);
        EditorApplication.Exit(report.summary.result == BuildResult.Succeeded ? 0 : 1);
    }
}
