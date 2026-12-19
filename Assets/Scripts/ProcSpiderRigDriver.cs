using System;
using UnityEngine;
using UnityEngine.Animations.Rigging;
using UnityEngine.InputSystem;

// Move the anchor and publish controls before RigBuilder syncs the animation stream.
[DefaultExecutionOrder(-100), DisallowMultipleComponent]
public sealed class ProcSpiderRigDriver : MonoBehaviour
{
    public enum SupportGroup { A, B }
    public enum StepReason { None, Beat, Distance, Reach }

    [Serializable]
    public sealed class LegBinding
    {
        public string legName;
        public SupportGroup group;
        public Transform chainRoot, tip, target;
        public ChainIKConstraint constraint;
        [Min(0f)] public float inward;

        [NonSerialized] public Vector3 restLocal, rootLocal, segmentLengths;
        [NonSerialized] public Vector3 homeWS, plantedWS, startWS, endWS, outputWS;
        [NonSerialized] public Vector3 probeWS, normal;
        [NonSerialized] public float chainLength, startTime, endTime, progress, reachRatio, tipError;
        [NonSerialized] public bool swinging, grounded;
        [NonSerialized] public StepReason reason;
    }

    [Header("Binding")]
    [SerializeField] Transform anchor;
    [SerializeField] Animator animator;
    [SerializeField] RigBuilder rigBuilder;
    [SerializeField] Transform pelvis, pelvisTarget, abdomen, abdomenTarget;
    [SerializeField] LegBinding[] legs = Array.Empty<LegBinding>();

    [Header("Anchor controls")]
    [SerializeField] bool keyboardControl = true, followGroundHeight = true;
    [SerializeField, Min(0f)] float moveSpeed = 1.25f, turnSpeed = 65f;
    [SerializeField, Min(0.01f)] float groundHeightSmoothTime = 0.12f;
    [SerializeField] LayerMask groundMask = 1;
    [SerializeField, Min(0.1f)] float teleportDistance = 2f;

    [Header("Gait timing")]
    [SerializeField] bool gaitEnabled = true;
    [SerializeField, Min(0.01f)] float groupInterval = 0.25f, swingDuration = 0.28f;
    [SerializeField, Min(0.001f)] float emptyStepDistance = 0.012f, rescueDistance = 3f;

    [Header("Foot placement")]
    [SerializeField, Min(0f)] float predictionLeadSeconds = 1f, maxLead = 0.5f;
    [SerializeField, Min(0.01f)] float probeHalfHeight = 3.5f;
    [SerializeField, Range(0.5f, 1f)] float maxReachRatio = 0.93f;
    [SerializeField, Min(0f)] float maxLift = 1f, minLiftDistance = 0.2f, fullLiftDistance = 3.5f;
    [SerializeField] AnimationCurve liftCurve = new AnimationCurve(
        new Keyframe(0, 0), new Keyframe(0.5f, 1), new Keyframe(1, 0));

    [Header("Body and terrain")]
    [SerializeField] bool bodyEffectsEnabled = true;
    [SerializeField, Range(0f, 1f)] float bodyFollow = 0.5f, slopeFollow = 0.8f, abdomenLag = 0.55f;
    [SerializeField, Min(0.01f)] float bodySmoothTime = 0.18f, heightSmoothTime = 0.24f;
    [SerializeField, Min(0.01f)] float rotationSmoothTime = 0.12f, slopeSmoothTime = 0.18f, abdomenLagTime = 0.16f;
    [SerializeField, Min(0.01f)] float fullSpeed = 1.25f;
    [SerializeField, Min(0f)] float maxBodyOffset = 0.35f, bodyPitchDegrees = 5f, sink = 0.04f;
    [SerializeField, Min(0f)] float noiseAmplitude = 0.015f, noiseFrequency = 0.7f;
    [Header("Debug")]
    [SerializeField] bool drawGizmos = true;

    public Transform Anchor => anchor;
    public Transform Pelvis => pelvis;
    public Transform PelvisTarget => pelvisTarget;
    public LegBinding[] LegBindings => legs;
    public bool RigGraphValid => rigBuilder != null && rigBuilder.graph.IsValid();
    public float SlopeAngle => Quaternion.Angle(Quaternion.identity, slopeRotation);

    float scale, groundVelocity, heightVelocity, nextBeat, yawSpeed;
    Vector3 previousPosition, velocity, restPelvisLocal, bodyPosition, bodyVelocity;
    Vector3 angularVelocity, abdomenVelocity;
    Quaternion previousRotation, restPelvisRotation, restAbdomenRotation;
    Quaternion bodyRotation, abdomenRotation, slopeRotation = Quaternion.identity;
    SupportGroup nextGroup;
    bool initialized, moving;
    bool automationInputActive;
    Vector2 automationMove;
    float automationTurn;

    void Awake()
    {
        if (!CheckBindings())
        {
            enabled = false;
            return;
        }
        animator.applyRootMotion = false;
        animator.updateMode = AnimatorUpdateMode.Normal;
        animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        scale = Mathf.Max(0.001f, Mathf.Abs(anchor.lossyScale.x));
        restPelvisLocal = anchor.InverseTransformPoint(pelvis.position);
        restPelvisRotation = Quaternion.Inverse(anchor.rotation) * pelvis.rotation;
        restAbdomenRotation = Quaternion.Inverse(pelvis.rotation) * abdomen.rotation;
        foreach (var leg in legs)
        {
            var second = leg.tip.parent.parent;
            var third = leg.tip.parent;
            leg.restLocal = anchor.InverseTransformPoint(leg.tip.position);
            leg.rootLocal = anchor.InverseTransformPoint(leg.chainRoot.position);
            leg.segmentLengths = new Vector3(Vector3.Distance(leg.chainRoot.position, second.position),
                Vector3.Distance(second.position, third.position), Vector3.Distance(third.position, leg.tip.position));
            leg.chainLength = leg.segmentLengths.x + leg.segmentLengths.y + leg.segmentLengths.z;
            var data = leg.constraint.data;
            data.tolerance *= scale;
            leg.constraint.data = data;
        }
        initialized = true;
    }

    bool CheckBindings()
    {
        if (!anchor || !animator || !rigBuilder || !pelvis || !pelvisTarget || !abdomen || !abdomenTarget ||
            animator.transform != rigBuilder.transform || abdomen.parent != pelvis)
            return BindingError("Check Anchor, Animator, RigBuilder, Pelvis, Abdomen and their targets.");
        var layers = rigBuilder.layers;
        if (layers.Count != 2 || !layers[0].rig || !layers[1].rig ||
            layers[0].rig.name != "BodyRig" || layers[1].rig.name != "LegRig" || !layers[0].active || !layers[1].active)
            return BindingError("Expected active BodyRig then LegRig.");
        if (legs == null || legs.Length == 0) return BindingError("No legs configured.");
        for (int i = 0; i < legs.Length; i++)
        {
            var leg = legs[i];
            string label = $"Leg [{i}] {leg?.legName}";
            if (leg == null || string.IsNullOrWhiteSpace(leg.legName) || !leg.chainRoot || !leg.tip || !leg.target || !leg.constraint)
                return BindingError(label + " is missing a name, root, tip, target or constraint.");
            if (leg.group != SupportGroup.A && leg.group != SupportGroup.B)
                return BindingError(label + " has an invalid group index.");
            if (leg.tip.parent?.parent?.parent != leg.chainRoot || !leg.chainRoot.IsChildOf(pelvis) || leg.target.IsChildOf(pelvis))
                return BindingError(label + " requires three connected segments and an external target.");
            var data = leg.constraint.data;
            if (data.root != leg.chainRoot || data.tip != leg.tip || data.target != leg.target ||
                !leg.constraint.transform.IsChildOf(layers[1].rig.transform))
                return BindingError(label + " does not match the LegRig constraint.");
            for (int j = 0; j < i; j++)
            {
                var other = legs[j];
                if (other.legName == leg.legName || other.chainRoot == leg.chainRoot || other.tip == leg.tip ||
                    other.target == leg.target || other.constraint == leg.constraint)
                    return BindingError(label + $" duplicates [{j}] {other.legName}.");
            }
        }
        return true;
    }

    bool BindingError(string message)
    {
        Debug.LogError($"{name} · {message}", this);
        return false;
    }

    void OnEnable()
    {
        if (initialized) ResetPose();
    }

    void ResetPose()
    {
        previousPosition = anchor.position;
        previousRotation = anchor.rotation;
        velocity = bodyVelocity = angularVelocity = abdomenVelocity = Vector3.zero;
        yawSpeed = groundVelocity = heightVelocity = 0f;
        slopeRotation = Quaternion.identity;
        moving = false;
        nextGroup = SupportGroup.A;
        nextBeat = Time.time + groupInterval;
        ResetBody();
        foreach (var leg in legs)
        {
            leg.homeWS = anchor.TransformPoint(leg.restLocal);
            leg.plantedWS = leg.startWS = leg.endWS = leg.outputWS = Probe(leg, leg.homeWS);
            leg.startTime = leg.endTime = leg.progress = 0f;
            leg.swinging = false;
            leg.reason = StepReason.None;
            leg.target.position = leg.plantedWS;
        }
    }

    void Update()
    {
        float dt = Time.deltaTime;
        if (!initialized || dt <= 0f) return;
        if (automationInputActive) Move(automationMove, automationTurn, dt);
        else if (keyboardControl && Keyboard.current != null) Move(Keyboard.current, dt);
        bool hasFloor = Physics.Raycast(anchor.position + anchor.up * (4f * scale), -anchor.up,
            out var floor, 8f * scale, groundMask, QueryTriggerInteraction.Ignore);
        if (followGroundHeight && hasFloor)
        {
            float y = Mathf.SmoothDamp(anchor.position.y, floor.point.y, ref groundVelocity, groundHeightSmoothTime);
            anchor.position = new Vector3(anchor.position.x, y, anchor.position.z);
        }
        Vector3 delta = anchor.position - previousPosition;
        if (delta.magnitude > teleportDistance * scale || Quaternion.Angle(previousRotation, anchor.rotation) > 60f)
        {
            ResetPose();
            return;
        }
        velocity = Vector3.ProjectOnPlane(delta / dt, anchor.up);
        yawSpeed = Vector3.SignedAngle(previousRotation * Vector3.forward, anchor.forward, anchor.up) / dt;
        previousPosition = anchor.position;
        previousRotation = anchor.rotation;
        UpdateFeet(Time.time);
        if (bodyEffectsEnabled) UpdateBody(dt, hasFloor ? floor.normal : anchor.up);
        else ResetBody();
    }

    void Move(Keyboard keys, float dt)
    {
        float turn = keys.eKey.ReadValue() - keys.qKey.ReadValue();
        var input = new Vector2(keys.dKey.ReadValue() - keys.aKey.ReadValue(),
            keys.wKey.ReadValue() - keys.sKey.ReadValue());
        Move(input, turn, dt);
    }

    void Move(Vector2 input, float turn, float dt)
    {
        anchor.Rotate(Vector3.up, turn * turnSpeed * dt);
        var planarInput = new Vector3(input.x, 0f, input.y);
        anchor.position += anchor.TransformDirection(Vector3.ClampMagnitude(planarInput, 1f)) * (moveSpeed * scale * dt);
    }

    public void SetAutomationInput(Vector2 move, float turn)
    {
        automationMove = Vector2.ClampMagnitude(move, 1f);
        automationTurn = Mathf.Clamp(turn, -1f, 1f);
        automationInputActive = true;
    }

    public void ClearAutomationInput()
    {
        automationInputActive = false;
        automationMove = Vector2.zero;
        automationTurn = 0f;
    }

    void UpdateFeet(float now)
    {
        bool anySwing = false;
        foreach (var leg in legs)
        {
            leg.homeWS = anchor.TransformPoint(leg.restLocal);
            if (leg.swinging && now >= leg.endTime)
            {
                leg.plantedWS = leg.endWS;
                leg.swinging = false;
                leg.progress = 1f;
            }
            anySwing |= leg.swinging;
        }

        // Restart on A only after settling. Beat deadlines retain fractional frame time.
        bool inMotion = velocity.sqrMagnitude > 0.000001f || Mathf.Abs(yawSpeed) > 0.01f;
        if (inMotion && !moving && !anySwing)
        {
            nextGroup = SupportGroup.A;
            nextBeat = now;
        }
        moving = inMotion;
        while (now >= nextBeat)
        {
            if (gaitEnabled)
                foreach (var leg in legs)
                    if (!leg.swinging && leg.group == nextGroup) TryStep(leg, now, StepReason.Beat);
            nextGroup = nextGroup == SupportGroup.A ? SupportGroup.B : SupportGroup.A;
            nextBeat += Mathf.Max(0.01f, groupInterval);
        }

        foreach (var leg in legs)
        {
            if (gaitEnabled && !leg.swinging)
            {
                if (Vector3.Distance(leg.homeWS, leg.plantedWS) > rescueDistance * scale)
                    TryStep(leg, now, StepReason.Distance);
                else if (inMotion && Vector3.Distance(leg.chainRoot.position, leg.plantedWS) > leg.chainLength * maxReachRatio)
                    TryStep(leg, now, StepReason.Reach);
            }
            leg.outputWS = leg.plantedWS;
            if (leg.swinging)
            {
                float t = Mathf.Clamp01((now - leg.startTime) / Mathf.Max(0.0001f, leg.endTime - leg.startTime));
                float distance = Vector3.Distance(leg.startWS, leg.endWS) / scale;
                float lift = maxLift * scale * Mathf.InverseLerp(minLiftDistance, fullLiftDistance, distance);
                leg.progress = t;
                leg.outputWS = Vector3.Lerp(leg.startWS, leg.endWS, t) + anchor.up * (lift * liftCurve.Evaluate(t));
            }
            leg.target.position = leg.outputWS;
        }
    }

    void TryStep(LegBinding leg, float now, StepReason reason)
    {
        float endTime = now + swingDuration;
        float remaining = Mathf.Max(0f, endTime - now);
        Vector3 travel = velocity * remaining;
        Vector3 lead = Vector3.ClampMagnitude(velocity * predictionLeadSeconds, maxLead * scale);
        Vector3 inward = Vector3.ProjectOnPlane(leg.rootLocal - leg.restLocal, Vector3.up).normalized;
        float stride = Mathf.Clamp01(velocity.magnitude / (fullSpeed * scale));
        Vector3 candidate = leg.homeWS + travel + lead + anchor.TransformDirection(inward) * (leg.inward * scale * stride);
        var turn = Quaternion.AngleAxis(yawSpeed * remaining, anchor.up);
        var predictedRoot = anchor.position + travel + turn * (leg.chainRoot.position - anchor.position);
        Vector3 end = Probe(leg, candidate);
        float reach = leg.chainLength * maxReachRatio;
        // Recompute the horizontal radius at the sampled elevation. Reprobe after crossing a stair edge.
        for (int i = 0; i < 4 && (end - predictedRoot).sqrMagnitude > reach * reach; i++)
        {
            Vector3 delta = end - predictedRoot;
            float height = Vector3.Dot(delta, anchor.up);
            float radius = Mathf.Sqrt(Mathf.Max(0f, reach * reach - height * height));
            Vector3 horizontal = Vector3.ProjectOnPlane(delta, anchor.up);
            end = Probe(leg, end - horizontal + horizontal.normalized * (radius * 0.99f));
        }
        if (Vector3.Distance(leg.plantedWS, end) <= emptyStepDistance * scale) return;
        leg.reason = reason;
        leg.startWS = leg.plantedWS;
        leg.endWS = end;
        leg.startTime = now;
        leg.endTime = endTime;
        leg.swinging = true;
    }

    Vector3 Probe(LegBinding leg, Vector3 candidate)
    {
        leg.probeWS = candidate;
        float half = probeHalfHeight * scale;
        leg.grounded = Physics.Raycast(candidate + anchor.up * half, -anchor.up, out var hit,
            2f * half, groundMask, QueryTriggerInteraction.Ignore);
        leg.normal = leg.grounded ? hit.normal : anchor.up;
        return leg.grounded ? hit.point : candidate;
    }

    void UpdateBody(float dt, Vector3 normal)
    {
        Vector3 offset = Vector3.zero;
        foreach (var leg in legs) offset += leg.outputWS - leg.homeWS;
        offset = Vector3.ClampMagnitude(offset * (bodyFollow / legs.Length), maxBodyOffset * scale);
        float speed = Mathf.Clamp01(velocity.magnitude / (fullSpeed * scale));
        float time = Time.time * noiseFrequency;
        var noise = new Vector3(Mathf.PerlinNoise(time, 3f), Mathf.PerlinNoise(5f, time * 1.27f),
            Mathf.PerlinNoise(time * 0.83f, 9f)) * 2f - Vector3.one;
        var goal = anchor.TransformPoint(restPelvisLocal) + offset + (noise * noiseAmplitude - anchor.up * (speed * sink)) * scale;

        // Keep world-space spring history independent of the moving parent of the controls.
        float y = Mathf.SmoothDamp(bodyPosition.y, goal.y, ref heightVelocity, heightSmoothTime);
        goal.y = bodyPosition.y;
        bodyPosition = Vector3.SmoothDamp(bodyPosition, goal, ref bodyVelocity, bodySmoothTime);
        bodyPosition.y = y;
        slopeRotation = Quaternion.Slerp(slopeRotation, Quaternion.FromToRotation(anchor.up, normal),
            1f - Mathf.Exp(-dt / slopeSmoothTime));
        var slope = Quaternion.Slerp(Quaternion.identity, slopeRotation, slopeFollow);
        var pitch = Quaternion.AngleAxis(bodyPitchDegrees * speed, Vector3.Cross(anchor.up, velocity.normalized));
        var desired = slope * pitch * anchor.rotation * restPelvisRotation;
        bodyRotation = Spring(bodyRotation, desired, ref angularVelocity, rotationSmoothTime);
        pelvisTarget.SetPositionAndRotation(bodyPosition, bodyRotation);
        var abdomenGoal = bodyRotation * restAbdomenRotation;
        abdomenRotation = Spring(abdomenRotation, abdomenGoal, ref abdomenVelocity, abdomenLagTime);
        abdomenTarget.rotation = Quaternion.Slerp(abdomenGoal, abdomenRotation, abdomenLag);
    }

    static Quaternion Spring(Quaternion current, Quaternion goal, ref Vector3 rate, float smoothTime)
    {
        // Damp the shortest world-space rotation error without an Euler wrap at 360 degrees.
        (current * Quaternion.Inverse(goal)).ToAngleAxis(out float angle, out Vector3 axis);
        var error = axis * Mathf.DeltaAngle(0f, angle);
        var residual = Vector3.SmoothDamp(error, Vector3.zero, ref rate, smoothTime);
        return residual.sqrMagnitude < 0.000001f ? goal : Quaternion.AngleAxis(residual.magnitude, residual.normalized) * goal;
    }

    void ResetBody()
    {
        bodyVelocity = angularVelocity = abdomenVelocity = Vector3.zero;
        heightVelocity = 0f;
        slopeRotation = Quaternion.identity;
        bodyPosition = anchor.TransformPoint(restPelvisLocal);
        bodyRotation = anchor.rotation * restPelvisRotation;
        abdomenRotation = bodyRotation * restAbdomenRotation;
        pelvisTarget.SetPositionAndRotation(bodyPosition, bodyRotation);
        abdomenTarget.rotation = abdomenRotation;
    }

    void LateUpdate()
    {
        if (!initialized) return;
        foreach (var leg in legs)
        {
            leg.reachRatio = Vector3.Distance(leg.chainRoot.position, leg.target.position) / leg.chainLength;
            leg.tipError = Vector3.Distance(leg.tip.position, leg.target.position);
        }
    }

    void OnDrawGizmosSelected()
    {
        if (!drawGizmos || !initialized) return;
        foreach (var leg in legs)
        {
            Gizmos.color = leg.group == SupportGroup.A ? new Color(1f, 0.35f, 0.1f) : Color.cyan;
            Gizmos.DrawWireCube(leg.homeWS, Vector3.one * (0.16f * scale));
            Gizmos.DrawSphere(leg.plantedWS, 0.06f * scale);
            Gizmos.DrawWireSphere(leg.endWS, 0.13f * scale);
            Gizmos.DrawLine(leg.plantedWS, leg.endWS);
            Gizmos.color = Color.magenta;
            Gizmos.DrawWireSphere(leg.outputWS, 0.08f * scale);
            Gizmos.color = Color.white;
            Gizmos.DrawSphere(leg.tip.position, 0.035f * scale);
            Gizmos.DrawLine(leg.tip.position, leg.target.position);
            Gizmos.color = leg.grounded ? Color.green : Color.red;
            var ray = anchor.up * (probeHalfHeight * scale);
            Gizmos.DrawLine(leg.probeWS + ray, leg.probeWS - ray);
            if (!leg.grounded) continue;
            Gizmos.color = Color.yellow;
            Gizmos.DrawRay(leg.endWS, leg.normal * (0.35f * scale));
        }
    }
}
