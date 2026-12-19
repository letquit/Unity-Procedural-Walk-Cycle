using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Animations.Rigging;
using UnityEngine.SceneManagement;
using Group = ProcSpiderRigDriver.SupportGroup;

public static class ProcSpiderSceneBuilder
{
    const string ScenePath = "Assets/Scenes/ProcSpiderWalk.unity";
    const string PrefabPath = "Assets/Prefabs/ProcSpider.prefab";
    const string ModelPath = "Assets/Meshs/ProcSpiderBlockoutSKM.fbx";
    static readonly Group[] Groups = { Group.A, Group.B, Group.B, Group.A, Group.A, Group.B, Group.B, Group.A };

    [MenuItem("Tools/ProcSpider/Build Stage Five Terrain")]
    public static void BuildTerrainMenu() => Debug.Log(BuildTerrain());

    public static string BuildTerrain()
    {
        var scene = SceneManager.GetSceneByPath(ScenePath);
        if (EditorApplication.isPlayingOrWillChangePlaymode || !scene.IsValid() || !scene.isLoaded)
            return "ERROR open " + ScenePath + " in Edit Mode";

        var roots = scene.GetRootGameObjects();
        var topStep = roots.FirstOrDefault(root => root.name == "Step 4")?.transform;
        var slopeUp = roots.FirstOrDefault(root => root.name == "Slope Up")?.transform;
        var stairLanding = roots.FirstOrDefault(root => root.name == "Stair landing")?.transform;
        if (!topStep || !slopeUp || !stairLanding) return "ERROR expected Step 4, slope and stair landing";

        // Join the walkable faces, with a small overlap so probes cannot hit the floor below a seam.
        const float stepStart = 8.65f, slopeStart = 14f, overlap = 0.01f;
        float stepDepth = slopeStart + overlap - stepStart;
        topStep.position = new Vector3(0f, 0.34f, stepStart + stepDepth * 0.5f);
        topStep.localScale = new Vector3(9f, 0.68f, stepDepth);

        var foot = new Vector3(0f, topStep.position.y + topStep.localScale.y * 0.5f, slopeStart);
        slopeUp.rotation = Quaternion.Euler(-18f, 0f, 0f);
        slopeUp.localScale = new Vector3(9f, 0.24f, 7.2f);
        var crest = foot + slopeUp.forward * slopeUp.localScale.z;
        slopeUp.position = (foot + crest - slopeUp.up * slopeUp.localScale.y) * 0.5f;

        stairLanding.localScale = new Vector3(9f, 0.9f, 8.6f);
        stairLanding.position = crest + new Vector3(0f, -stairLanding.localScale.y * 0.5f,
            stairLanding.localScale.z * 0.5f - overlap);
        EditorSceneManager.MarkSceneDirty(scene);
        if (!EditorSceneManager.SaveScene(scene)) return "ERROR saving " + ScenePath;
        return $"UP_SLOPE={slopeUp.position:F2} {slopeUp.eulerAngles:F1} LANDING={stairLanding.position:F2} {stairLanding.lossyScale:F2}";
    }

    [MenuItem("Tools/ProcSpider/Build Stage One")]
    public static void BuildStageOneMenu() => Debug.Log(BuildStageOne());

    public static string BuildStageOne()
    {
        var scene = SceneManager.GetActiveScene();
        if (EditorApplication.isPlayingOrWillChangePlaymode || scene.path != ScenePath)
            return "ERROR open " + ScenePath + " in Edit Mode";

        var roots = scene.GetRootGameObjects();
        var spiders = roots.Where(root => root.name == "ProcSpider").ToArray();
        if (spiders.Length != 1) return "ERROR expected exactly one ProcSpider root";
        var camera = roots.FirstOrDefault(root => root.name == "Main Camera")?.GetComponent<SpiderDemoCamera>();
        if (camera == null) return "ERROR Main Camera requires SpiderDemoCamera";

        var anchor = spiders[0];
        if (PrefabUtility.IsPartOfPrefabInstance(anchor))
        {
            if (PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(anchor) != PrefabPath)
                return "ERROR ProcSpider is linked to a different prefab";

            // Edit the asset so rebinding does not apply unrelated scene overrides.
            var contents = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                Bind(contents.transform);
                PrefabUtility.SaveAsPrefabAsset(contents, PrefabPath, out bool saved);
                if (!saved) return "ERROR saving " + PrefabPath;
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contents);
            }
        }
        else
        {
            Bind(anchor.transform);
            PrefabUtility.SaveAsPrefabAssetAndConnect(anchor, PrefabPath, InteractionMode.AutomatedAction, out bool saved);
            if (!saved) return "ERROR connecting " + PrefabPath;
        }

        var cameraSettings = new SerializedObject(camera);
        cameraSettings.FindProperty("target").objectReferenceValue = anchor.transform;
        cameraSettings.ApplyModifiedProperties();
        EditorSceneManager.MarkSceneDirty(scene);
        if (!EditorSceneManager.SaveScene(scene)) return "ERROR saving " + ScenePath;
        return $"SCENE={scene.path} PREFAB={PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(anchor)} " +
               $"RIG_LAYERS=BodyRig,LegRig CHAINS={anchor.GetComponentsInChildren<ChainIKConstraint>(true).Length}";
    }

    static void Bind(Transform anchor)
    {
        var model = anchor.Find("ProcSpiderBlockoutSKM");
        if (model == null)
        {
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(ModelPath);
            if (asset == null) throw new InvalidOperationException("Missing " + ModelPath);
            model = ((GameObject)PrefabUtility.InstantiatePrefab(asset, anchor)).transform;
            model.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
            model.localScale = Vector3.one;
        }

        var pelvis = RequireBone(model, "Armature/Root/Pelvis");
        var abdomen = RequireBone(pelvis, "Abdomen");
        var targets = anchor.Find("ControlTargets");
        if (targets != null)
        {
            if (model.Find("ControlTargets") != null) throw new InvalidOperationException("Duplicate ControlTargets");
            targets.SetParent(model, false);
        }
        else targets = Child(model, "ControlTargets");

        var animator = Ensure<Animator>(model);
        animator.applyRootMotion = false;
        animator.updateMode = AnimatorUpdateMode.Normal;
        var bodyRig = Ensure<Rig>(Child(model, "BodyRig"));
        var legRig = Ensure<Rig>(Child(model, "LegRig"));
        var builder = Ensure<RigBuilder>(model);
        builder.layers = new List<RigLayer> { new RigLayer(bodyRig, true), new RigLayer(legRig, true) };

        var pelvisTarget = Target(targets, pelvis);
        var abdomenTarget = Target(targets, abdomen);
        var parent = Ensure<MultiParentConstraint>(Child(bodyRig.transform, "PelvisConstraint"));
        parent.weight = 1f;
        parent.data = new MultiParentConstraintData
        {
            constrainedObject = pelvis, sourceObjects = Source(pelvisTarget),
            maintainPositionOffset = false, maintainRotationOffset = false,
            constrainedPositionXAxis = true, constrainedPositionYAxis = true, constrainedPositionZAxis = true,
            constrainedRotationXAxis = true, constrainedRotationYAxis = true, constrainedRotationZAxis = true
        };
        var rotation = Ensure<MultiRotationConstraint>(Child(bodyRig.transform, "AbdomenConstraint"));
        rotation.weight = 1f;
        rotation.data = new MultiRotationConstraintData
        {
            constrainedObject = abdomen, sourceObjects = Source(abdomenTarget), maintainOffset = false,
            constrainedXAxis = true, constrainedYAxis = true, constrainedZAxis = true
        };

        var driver = new SerializedObject(Ensure<ProcSpiderRigDriver>(anchor));
        driver.FindProperty("anchor").objectReferenceValue = anchor;
        driver.FindProperty("animator").objectReferenceValue = animator;
        driver.FindProperty("rigBuilder").objectReferenceValue = builder;
        driver.FindProperty("pelvis").objectReferenceValue = pelvis;
        driver.FindProperty("pelvisTarget").objectReferenceValue = pelvisTarget;
        driver.FindProperty("abdomen").objectReferenceValue = abdomen;
        driver.FindProperty("abdomenTarget").objectReferenceValue = abdomenTarget;
        var legs = driver.FindProperty("legs");
        legs.arraySize = Groups.Length;
        for (int i = 0; i < Groups.Length; i++)
        {
            int pair = i / 2 + 1;
            string name = $"Leg{pair}_{(i % 2 == 0 ? "L" : "R")}";
            var root = RequireBone(pelvis, $"{name}/{name}.001");
            var tip = RequireBone(root, $"{name}.002/{name}.003/{name}.004");
            var target = Target(targets, tip, name);
            var chain = Ensure<ChainIKConstraint>(Child(legRig.transform, name + "Constraint"));
            chain.weight = 1f;
            chain.data = new ChainIKConstraintData
            {
                root = root, tip = tip, target = target,
                chainRotationWeight = 1f, tipRotationWeight = 0f,
                maintainTargetPositionOffset = false, maintainTargetRotationOffset = false,
                maxIterations = 48, tolerance = 0.0005f
            };
            var leg = legs.GetArrayElementAtIndex(i);
            leg.FindPropertyRelative("legName").stringValue = name;
            leg.FindPropertyRelative("group").enumValueIndex = (int)Groups[i];
            leg.FindPropertyRelative("inward").floatValue = pair == 3 ? 0.30f : 0f;
            leg.FindPropertyRelative("chainRoot").objectReferenceValue = root;
            leg.FindPropertyRelative("tip").objectReferenceValue = tip;
            leg.FindPropertyRelative("target").objectReferenceValue = target;
            leg.FindPropertyRelative("constraint").objectReferenceValue = chain;
        }
        driver.ApplyModifiedPropertiesWithoutUndo();
    }

    static WeightedTransformArray Source(Transform target)
    {
        var sources = new WeightedTransformArray();
        sources.Add(new WeightedTransform(target, 1f));
        return sources;
    }

    static T Ensure<T>(Transform node) where T : Component =>
        node.TryGetComponent<T>(out var value) ? value : node.gameObject.AddComponent<T>();

    static Transform RequireBone(Transform parent, string path) =>
        parent.Find(path) ?? throw new InvalidOperationException($"Missing bone {parent.name}/{path}");

    static Transform Child(Transform parent, string name)
    {
        var child = parent.Find(name);
        if (child != null) return child;
        child = new GameObject(name).transform;
        child.SetParent(parent, false);
        return child;
    }

    static Transform Target(Transform parent, Transform bone, string name = null)
    {
        var target = Child(parent, (name ?? bone.name) + "Target");
        target.SetPositionAndRotation(bone.position, bone.rotation);
        return target;
    }
}
