using System.IO;
using System.Linq;
using Tensei.Cabinet.App;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Tensei.Cabinet.Editor
{
    /// <summary>
    /// Idempotent project configuration (run in batch mode: -executeMethod Tensei.Cabinet.Editor.ProjectSetup.Run).
    /// Everything that matters for the cabinet is set here in code so a fresh clone is reproducible.
    /// </summary>
    public static class ProjectSetup
    {
        public const string CabinetScene = "Assets/Tensei/Scenes/Cabinet.unity";

        public static void Run()
        {
            PlayerSettings.companyName = "class_tensei";
            PlayerSettings.productName = "ClassTensei";
            PlayerSettings.bundleVersion = "1.0.0";
            PlayerSettings.colorSpace = ColorSpace.Linear;
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, ScriptingImplementation.Mono2x);
            PlayerSettings.SetApiCompatibilityLevel(NamedBuildTarget.Standalone, ApiCompatibilityLevel.NET_Standard);
            PlayerSettings.defaultScreenWidth = 3840;
            PlayerSettings.defaultScreenHeight = 2160;
            PlayerSettings.fullScreenMode = FullScreenMode.FullScreenWindow;
            PlayerSettings.resizableWindow = false;
            PlayerSettings.runInBackground = true;
            PlayerSettings.visibleInBackground = true;
            PlayerSettings.usePlayerLog = true;
            PlayerSettings.forceSingleInstance = false;
            PlayerSettings.SplashScreen.show = false;
            PlayerSettings.SplashScreen.showUnityLogo = false;
            PlayerSettings.stripEngineCode = false;
            PlayerSettings.SetManagedStrippingLevel(NamedBuildTarget.Standalone, ManagedStrippingLevel.Disabled);
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneLinux64, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneLinux64, new[] { GraphicsDeviceType.OpenGLCore, GraphicsDeviceType.Vulkan });

            ConfigureUrp();
            IncludeShaders();
            ImportTmpEssentials();
            EnsureScene();
            EnsureCinematicAssets();
            AssetDatabase.SaveAssets();
            Debug.Log("[tensei] project setup done");
        }

        static void ConfigureUrp()
        {
            var pc = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>("Assets/Settings/PC_RPAsset.asset");
            if (pc == null) { Debug.LogError("[tensei] PC_RPAsset missing"); return; }
            pc.supportsHDR = false;
            pc.msaaSampleCount = 1;
            pc.renderScale = 1f;
            pc.upscalingFilter = UpscalingFilterSelection.Point;
            pc.supportsCameraDepthTexture = false;
            pc.supportsCameraOpaqueTexture = false;
            EditorUtility.SetDirty(pc);
            GraphicsSettings.defaultRenderPipeline = pc;
            int levels = QualitySettings.names.Length;
            int current = QualitySettings.GetQualityLevel();
            for (int i = 0; i < levels; i++)
            {
                QualitySettings.SetQualityLevel(i, false);
                QualitySettings.renderPipeline = pc;
                QualitySettings.antiAliasing = 0;
                QualitySettings.vSyncCount = 1;
            }
            QualitySettings.SetQualityLevel(current, false);
        }

        static void IncludeShaders()
        {
            var gs = AssetDatabase.LoadAssetAtPath<Object>("ProjectSettings/GraphicsSettings.asset");
            var so = new SerializedObject(gs);
            var arr = so.FindProperty("m_AlwaysIncludedShaders");
            foreach (var name in new[] { "Tensei/VertexColor", "TextMeshPro/Distance Field", "TextMeshPro/Mobile/Distance Field", "UI/Default" })
            {
                var sh = Shader.Find(name);
                if (sh == null) { Debug.LogWarning("[tensei] shader not found: " + name); continue; }
                bool present = false;
                for (int i = 0; i < arr.arraySize; i++) if (arr.GetArrayElementAtIndex(i).objectReferenceValue == sh) present = true;
                if (present) continue;
                arr.InsertArrayElementAtIndex(arr.arraySize);
                arr.GetArrayElementAtIndex(arr.arraySize - 1).objectReferenceValue = sh;
            }
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        static void ImportTmpEssentials()
        {
            // TMP Essential Resources are committed (extracted from com.unity.ugui's unitypackage by tools/unity/import_tmp_essentials.py)
            if (!File.Exists("Assets/TextMesh Pro/Resources/TMP Settings.asset")) Debug.LogError("[tensei] TMP Essential Resources missing: run tools/unity/import_tmp_essentials.py");
        }

        /// <summary>Materials and the post-processing profile of the cinematics live in Resources so that the player
        /// build includes exactly these shader variants (URP Lit/Unlit, MToon10 for VRMs).</summary>
        static void EnsureCinematicAssets()
        {
            const string dir = "Assets/Tensei/Cinematics/Resources/Cine";
            Directory.CreateDirectory(dir);
            void Mat(string name, string shader, System.Action<Material> init)
            {
                string path = $"{dir}/{name}.mat";
                if (File.Exists(path)) return;
                var sh = Shader.Find(shader);
                if (sh == null) { Debug.LogError("[tensei] shader not found: " + shader); return; }
                var m = new Material(sh) { name = name };
                init?.Invoke(m);
                AssetDatabase.CreateAsset(m, path);
            }
            Mat("CineLit", "Universal Render Pipeline/Lit", m => { m.SetFloat("_Smoothness", 0.15f); });
            Mat("CineGlow", "Universal Render Pipeline/Unlit", null);
            Mat("MToonRef", "VRM10/Universal Render Pipeline/MToon10", null);
            string vp = $"{dir}/CineVolume.asset";
            if (!File.Exists(vp))
            {
                var prof = ScriptableObject.CreateInstance<VolumeProfile>();
                AssetDatabase.CreateAsset(prof, vp);
                var bloom = prof.Add<Bloom>(true); bloom.threshold.Override(0.78f); bloom.intensity.Override(1.3f); bloom.scatter.Override(0.72f);
                bloom.tint.Override(new Color(1f, 0.9f, 0.75f));
                var ca = prof.Add<ColorAdjustments>(true); ca.contrast.Override(12f); ca.saturation.Override(8f); ca.postExposure.Override(0.1f);
                var vg = prof.Add<Vignette>(true); vg.intensity.Override(0.28f); vg.smoothness.Override(0.45f); vg.color.Override(new Color(0.06f, 0.05f, 0.12f));
                foreach (var c in prof.components) { c.name = c.GetType().Name; AssetDatabase.AddObjectToAsset(c, prof); }
                EditorUtility.SetDirty(prof);
            }
        }

        static void EnsureScene()
        {
            Directory.CreateDirectory("Assets/Tensei/Scenes");
            if (!File.Exists(CabinetScene))
            {
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var go = new GameObject("CabinetApp");
                go.AddComponent<CabinetApp>();
                EditorSceneManager.SaveScene(scene, CabinetScene);
            }
            var scenes = EditorBuildSettings.scenes.Where(s => s.path != CabinetScene && File.Exists(s.path) && !s.path.Contains("SampleScene")).ToList();
            scenes.Insert(0, new EditorBuildSettingsScene(CabinetScene, true));
            EditorBuildSettings.scenes = scenes.ToArray();
            if (File.Exists("Assets/Scenes/SampleScene.unity")) AssetDatabase.DeleteAsset("Assets/Scenes");
        }
    }

    /// <summary>Import settings that keep scan-screen textures byte-exact (vision-interface §2.1).</summary>
    public sealed class ScanTextureImport : AssetPostprocessor
    {
        void OnPreprocessTexture()
        {
            if (!assetPath.Contains("/Resources/Scan/")) return;
            var ti = (TextureImporter)assetImporter;
            ti.textureType = TextureImporterType.Default;
            ti.sRGBTexture = true;
            ti.mipmapEnabled = false;
            ti.filterMode = FilterMode.Point;
            ti.textureCompression = TextureImporterCompression.Uncompressed;
            ti.npotScale = TextureImporterNPOTScale.None;
            ti.isReadable = true;
            ti.alphaSource = TextureImporterAlphaSource.None;
            ti.maxTextureSize = 4096;
            ti.wrapMode = TextureWrapMode.Clamp;
            ti.anisoLevel = 0;
        }
    }
}
