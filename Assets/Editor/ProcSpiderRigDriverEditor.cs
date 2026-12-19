using UnityEditor;
using UnityEngine;

[CustomEditor(typeof(ProcSpiderRigDriver))]
public sealed class ProcSpiderRigDriverEditor : Editor
{
    int selectedLeg;
    public override bool RequiresConstantRepaint() => Application.isPlaying;

    public override void OnInspectorGUI()
    {
        DrawDefaultInspector();
        var driver = (ProcSpiderRigDriver)target;
        var legs = driver.LegBindings;
        if (!Application.isPlaying || legs == null || legs.Length == 0) return;

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Runtime diagnostics", EditorStyles.boldLabel);
        EditorGUILayout.LabelField("Rig graph", driver.RigGraphValid ? "Valid" : "Invalid");
        EditorGUILayout.LabelField("Smoothed slope", $"{driver.SlopeAngle:F1}°");
        selectedLeg = EditorGUILayout.IntSlider("Leg index", selectedLeg, 0, legs.Length - 1);
        var leg = legs[selectedLeg];
        if (leg == null) return;
        EditorGUILayout.LabelField(leg.legName + " · " + leg.group, leg.grounded ? "Ground" : "No ground");
        EditorGUILayout.LabelField("Last trigger", leg.reason.ToString());
        EditorGUILayout.LabelField("Phase", leg.swinging ? $"Swing {leg.progress:P0}" : "Stance");
        EditorGUILayout.LabelField("Chain usage", $"{leg.reachRatio:P1} of {leg.chainLength:F3} m");
        EditorGUILayout.LabelField("Tip to target", $"{leg.tipError * 1000f:F2} mm");
    }
}
