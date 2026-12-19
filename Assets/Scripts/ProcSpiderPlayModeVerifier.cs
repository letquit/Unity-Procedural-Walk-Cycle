#if UNITY_EDITOR
using System.Text;
using UnityEditor;
using UnityEngine;

// Attach only in Play Mode. A virtual keyboard exercises the same input path as the demo.
[DefaultExecutionOrder(-200)]
public sealed class ProcSpiderPlayModeVerifier : MonoBehaviour
{
    const int Hz = 60;
    const int SetupFrames = 60;
    const int CooldownFrames = 30;
    ProcSpiderRigDriver driver;
    float oldDelta;
    bool oldBackground, oldEffects;
    int frame, phase;
    bool phaseStarted;
    bool cooldown;
    bool baselineCaptured;
    Vector3 origin;
    Quaternion rotation, restPelvis, restAbdomen;
    Transform abdomen;
    readonly Vector3[] previousPlant = new Vector3[8];
    readonly bool[] wasSwinging = new bool[8];
    float tipDrift, targetDrift, thirdError, usage, tilt, lag, lift, stride, stopDrift;
    float maxSlope, highestY, maxDrop;
    float firstA, firstB, firstTime;
    int steps, misses;
    string events;
    readonly StringBuilder results = new StringBuilder();
    public string Report => results.ToString();

    // First three phases cover gait. Next come reach and reversals, then body and terrain.
    static readonly (string name, int frames)[] Route =
    {
        ("idle", 60), ("forward", 150), ("stop", 84), ("turn", 90),
        ("recover", 90), ("slowDrag", 120), ("back", 90), ("left", 90),
        ("right", 90), ("brake", 84), ("turnLeft", 90), ("settle", 90),
        ("diagonal", 60), ("bodyOff", 90), ("uphill", 480), ("crest", 120),
        ("downhill", 360), ("side", 300), ("stairs", 480), ("landing", 90)
    };

    void Start()
    {
        driver = GetComponent<ProcSpiderRigDriver>();
        if (!driver || !driver.RigGraphValid || driver.LegBindings.Length != 8)
        {
            Debug.LogError("ProcSpider check requires a running eight-leg rig.");
            enabled = false;
            return;
        }
        oldBackground = Application.runInBackground;
        oldDelta = Time.captureDeltaTime;
        oldEffects = new SerializedObject(driver).FindProperty("bodyEffectsEnabled").boolValue;
        Application.runInBackground = true;
        Time.captureDeltaTime = 1f / Hz;
        abdomen = driver.Pelvis.Find("Abdomen");
        restPelvis = Quaternion.Inverse(transform.rotation) * driver.Pelvis.rotation;
        restAbdomen = Quaternion.Inverse(driver.Pelvis.rotation) * abdomen.rotation;
    }

    void Teleport(Vector3 position, float yaw = 0f)
    {
        driver.enabled = false;
        transform.SetPositionAndRotation(position, Quaternion.Euler(0, yaw, 0));
        driver.enabled = true;
    }

    void Effects(bool value)
    {
        var settings = new SerializedObject(driver);
        settings.FindProperty("bodyEffectsEnabled").boolValue = value;
        settings.ApplyModifiedPropertiesWithoutUndo();
    }

    void Begin(string name)
    {
        switch (name)
        {
            case "idle": case "slowDrag": case "back": case "diagonal": Teleport(Vector3.zero); break;
            case "bodyOff": Effects(false); Teleport(Vector3.zero); break;
            case "uphill": Effects(true); Teleport(new Vector3(0, 0.68f, 14f)); break;
            case "downhill": Teleport(new Vector3(0,0.6f,-7f)); break;
            case "side": Teleport(new Vector3(9f,0.9f,0)); break;
            case "stairs": Teleport(new Vector3(0,0,4)); break;
        }
        CaptureBaseline();
    }

    void CaptureBaseline()
    {
        origin = transform.position;
        highestY = origin.y;
        maxDrop = 0f;
        rotation = transform.rotation;
        firstTime = Time.time;
        events = "";
        steps = misses = 0;
        firstA = firstB = -1f;
        tipDrift = targetDrift = thirdError = usage = tilt = lag = lift = stride = stopDrift = maxSlope = 0f;
        for (int i = 0; i < 8; i++)
        {
            var leg = driver.LegBindings[i];
            wasSwinging[i] = leg.swinging;
            previousPlant[i] = leg.plantedWS;
        }
    }

    void Update()
    {
        var part = Route[phase];
        if (!phaseStarted)
        {
            Begin(part.name);
            phaseStarted = true;
            cooldown = true;
            baselineCaptured = false;
        }
        if (cooldown)
        {
            driver.SetAutomationInput(Vector2.zero, 0f);
            return;
        }
        if (!baselineCaptured)
        {
            driver.SetAutomationInput(Vector2.zero, 0f);
            return;
        }
        Vector2 move = Vector2.zero;
        float turn = 0f;
        switch (part.name)
        {
            case "forward": case "bodyOff": case "uphill": move.y = 1f; break;
            case "back": move.y = -1f; break;
            case "downhill": move.y = 1f; break;
            case "left": move.x = -1f; break;
            case "right": case "side": move.x = 1f; break;
            case "stairs": move.y = 1f; break;
            case "diagonal": move = new Vector2(1f, 1f); break;
            case "turn": turn = 1f; break;
            case "turnLeft": turn = -1f; break;
            case "slowDrag": move.y = 0.15f; break;
        }
        driver.SetAutomationInput(move, turn);
    }

    void LateUpdate()
    {
        if (cooldown)
        {
            if (++frame >= CooldownFrames)
            {
                cooldown = false;
                frame = 0;
            }
            return;
        }
        if (!baselineCaptured)
        {
            if (++frame >= SetupFrames)
            {
                CaptureBaseline();
                baselineCaptured = true;
                frame = 0;
            }
            return;
        }
        var part = Route[phase];
        int mask = 0;
        for (int i = 0; i < 8; i++)
        {
            var leg = driver.LegBindings[i];
            if (!leg.grounded) misses++;
            if (i == 4 || i == 5)
            {
                thirdError = Mathf.Max(thirdError, Vector3.Distance(leg.tip.position, leg.target.position));
                usage = Mathf.Max(usage, Vector3.Distance(leg.chainRoot.position, leg.target.position) / leg.chainLength);
            }
            if (leg.swinging)
            {
                if (!wasSwinging[i]) { mask |= 1 << i; steps++; }
                stride = Mathf.Max(stride, Vector3.Distance(leg.startWS, leg.endWS));
                lift = Mathf.Max(lift, leg.outputWS.y - Mathf.Lerp(leg.startWS.y, leg.endWS.y, leg.progress));
            }
            else if (!wasSwinging[i])
            {
                tipDrift = Mathf.Max(tipDrift, Vector3.Distance(leg.tip.position, leg.plantedWS));
                targetDrift = Mathf.Max(targetDrift, Vector3.Distance(leg.target.position, leg.plantedWS));
                stopDrift = Mathf.Max(stopDrift, Vector3.Distance(leg.plantedWS, previousPlant[i]));
            }
            wasSwinging[i] = leg.swinging;
            previousPlant[i] = leg.plantedWS;
        }
        if (mask != 0)
        {
            float offset = Time.time - firstTime;
            if (mask == 0x99 && firstA < 0f) firstA = offset;
            if (mask == 0x66 && firstB < 0f) firstB = offset;
            if (events.Length < 64) events += $" {mask:X2}@{offset:F3}";
        }
        float angle = Quaternion.Angle(driver.Pelvis.rotation, transform.rotation * restPelvis);
        float delay = Quaternion.Angle(abdomen.rotation, driver.Pelvis.rotation * restAbdomen);
        maxSlope = Mathf.Max(maxSlope, driver.SlopeAngle);
        // Both uphill sections must keep climbing across the joins, even between valid endpoints.
        highestY = Mathf.Max(highestY, transform.position.y);
        maxDrop = Mathf.Max(maxDrop, highestY - transform.position.y);
        tilt = Mathf.Max(tilt, angle);
        lag = Mathf.Max(lag, delay);
        if (++frame < part.frames) return;
        Vector3 travel = Quaternion.Inverse(rotation) * (transform.position - origin);
        float yaw = Mathf.DeltaAngle(rotation.eulerAngles.y, transform.eulerAngles.y);
        bool settled = System.Array.TrueForAll(driver.LegBindings, l => !l.swinging);
        bool ok = driver.RigGraphValid && targetDrift < 0.0001f && stopDrift < 0.0001f && misses == 0;
        switch (part.name)
        {
            case "idle": ok &= steps == 0 && settled && travel.magnitude < 0.001f; break;
            case "forward": ok &= travel.z > 2.4f && firstA >= 0f && Mathf.Abs(firstB - firstA - 0.25f) < 0.02f; break;
            case "stop": case "brake": case "settle": case "recover": case "landing":
                ok &= settled && travel.magnitude < 0.01f && delay < 0.1f; break;
            case "turn": ok &= steps >= 8 && yaw > 90f; break;
            case "turnLeft": ok &= steps >= 8 && yaw < -90f && lag > 1f; break;
            case "slowDrag": ok &= steps >= 8 && stride < 0.5f && lift < 0.10f; break;
            case "back": ok &= travel.z < -1.8f; break;
            case "left": ok &= travel.x < -1.8f; break;
            case "right": ok &= travel.x > 1.8f; break;
            case "diagonal": ok &= travel.x > 0.8f && travel.z > 0.8f; break;
            case "bodyOff": ok &= steps >= 8 && tilt < 0.15f; break;
            case "uphill": ok &= travel.y > 1.15f && maxSlope > 10f && tilt > 5f && maxDrop < 0.01f; break;
            case "downhill": ok &= travel.y < -0.25f && maxSlope > 10f && tilt > 5f; break;
            case "side": ok &= travel.y > 0.25f && maxSlope > 10f; break;
            case "stairs": ok &= travel.y > 0.65f && steps > 40 && maxDrop < 0.01f; break;
        }
        string line = $"{part.name} {(ok ? "PASS" : "FAIL")} n={frame} local={travel:F3} yaw={yaw:F1} " +
            $"steps={steps} settled={settled} drift={tipDrift:F6} target={targetDrift:F6} plant={stopDrift:F6} third={thirdError:F6} reach={usage:P1} " +
            $"lift={lift:F3} stride={stride:F3} tilt={tilt:F2}/{angle:F2} lag={lag:F2}/{delay:F2} slope={maxSlope:F2}/{driver.SlopeAngle:F2} drop={maxDrop:F3} miss={misses}{events}";
        results.AppendLine(line);
        Debug.Log("SpiderCheck " + line, driver);
        frame = 0;
        if (!ok || ++phase == Route.Length) enabled = false;
        else phaseStarted = false;
    }

    void OnDisable()
    {
        Time.captureDeltaTime = oldDelta;
        Application.runInBackground = oldBackground;
        if (driver && Application.isPlaying)
        {
            driver.ClearAutomationInput();
            Effects(oldEffects);
            Teleport(Vector3.zero);
        }
    }
}
#endif
