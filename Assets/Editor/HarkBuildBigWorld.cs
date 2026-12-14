using System;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

// Hark: headless Android test build of the BigWorld batch. Installs next to the
// existing game (separate application id) so it never clashes with its signature.
public static class HarkBuildBigWorld
{
    public static void BuildAndroidTest()
    {
        try
        {
            PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.Android, "com.rabbit.motonative.phase1.unity.bigworld");
            PlayerSettings.productName = "MotoDistrict BigWorld";
            PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.Android, ScriptingImplementation.IL2CPP);
            PlayerSettings.Android.useCustomKeystore = false;
            EditorUserBuildSettings.buildAppBundle = false;
            BuildAll.EnsureAlwaysIncludedShaders();
            BuildAll.EnsureMobileCascadedShadows();
            var rep = BuildPipeline.BuildPlayer(new[] { "Assets/Scenes/Main.unity" }, "build/android/MotoDistrict_BigWorld.apk", BuildTarget.Android, BuildOptions.None);
            var s = rep.summary;
            Debug.Log($"HARK_BUILD_RESULT result={s.result} size={s.totalSize} time_s={s.totalTime.TotalSeconds:F1} errors={s.totalErrors}");
            EditorApplication.Exit(s.result == BuildResult.Succeeded ? 0 : 1);
        }
        catch (Exception e)
        {
            Debug.LogError("HARK_BUILD_FAILED " + e);
            EditorApplication.Exit(1);
        }
    }
    // Windows x64 test build (Mono: IL2CPP for Windows cannot be cross-built on the Linux runner).
    public static void BuildWindowsTest()
    {
        try
        {
            PlayerSettings.productName = "MotoDistrict BigWorld";
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, ScriptingImplementation.Mono2x);
            BuildAll.EnsureAlwaysIncludedShaders();
            var rep = BuildPipeline.BuildPlayer(new[] { "Assets/Scenes/Main.unity" }, "build/windows/MotoDistrict_BigWorld.exe", BuildTarget.StandaloneWindows64, BuildOptions.None);
            var s = rep.summary;
            Debug.Log($"HARK_BUILD_RESULT windows result={s.result} size={s.totalSize} time_s={s.totalTime.TotalSeconds:F1} errors={s.totalErrors}");
            EditorApplication.Exit(s.result == BuildResult.Succeeded ? 0 : 1);
        }
        catch (Exception e)
        {
            Debug.LogError("HARK_BUILD_FAILED windows " + e);
            EditorApplication.Exit(1);
        }
    }
}
