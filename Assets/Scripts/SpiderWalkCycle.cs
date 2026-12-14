using UnityEngine;

/// <summary>
/// 蜘蛛程序化行走系统。
/// 数据流：
///   ① Anchor Transform（外层移动）→ 驱动 restFoot 的世界位置 home
///   ② home 与 placement（上次落点）比较 → 决定哪条腿要迈
///   ③ 迈步时用速度预测落点 + 射线找地面 → 更新 placement
///   ④ Leg.Solve 用两骨骼解析 IK 把脚插值到 target
///   ⑤ PositionPelvis 让骨盆跟随脚中心、倾斜到地面
///
/// 关键状态关系（每条腿）：
///   home      每帧从 restFoot 重算 = "如果脚粘在身体上，现在在哪"（随锚点移动）
///   placement 上次决定的落地目标（世界空间，锁定不随身体移动）
///   target    当前实际脚位置（IK 求解目标）
///             落地时 = placement；摆动时 = Lerp(start→end) + 弧线
///   error     home - placement：期望位置与落点的水平偏差
/// </summary>
[DisallowMultipleComponent]
public sealed class SpiderWalkCycle : MonoBehaviour
{
    // ===================== 锚点控制 =====================
    [Header("Anchor controls")]
    [SerializeField] bool keyboardControl = true;
    [SerializeField, Min(0f)] float moveSpeed = 1.25f;
    [SerializeField, Min(0f)] float turnSpeed = 65f;

    // ===================== 步态参数 =====================
    [Header("Gait")]
    // 步态周期上限（速度=0 时用这个值，否则按 strideLength/speed 算）
    [SerializeField, Min(0.1f)] float cycleDuration = 0.85f;
    // 摆动时长占周期的比例（0.2 = 摆动 20% 时间，支撑 80%）
    [SerializeField, Range(0.05f, 0.25f)] float swingFraction = 0.2f;
    // 步长（预测落点的最大超前距离）
    [SerializeField, Min(0.01f)] float strideLength = 0.68f;
    // 迈步触发阈值（脚与落点的水平误差超过它才迈）
    [SerializeField, Min(0.01f)] float stepDistance = 0.13f;
    // 抬腿高度
    [SerializeField, Min(0f)] float stepHeight = 0.23f;
    // 速度预测时间（用速度 × 时间 = 预测位移）
    [SerializeField, Min(0f)] float predictionTime = 0.32f;
    // 地面层
    [SerializeField] LayerMask groundMask = Physics.DefaultRaycastLayers;

    // ===================== 骨盆参数 =====================
    [Header("Pelvis")]
    // 骨盆离地面净空
    [SerializeField, Min(0f)] float clearance = 0.21f;
    // 骨盆跟随脚中心的比例（0=不动，1=完全跟随）
    [SerializeField, Range(0f, 1f)] float bodyFollow = 0.8f;
    // 平滑时间（SmoothDamp 用）
    [SerializeField, Min(0.01f)] float smoothTime = 0.11f;

    // ===================== 运行时状态 =====================
    readonly Leg[] legs = new Leg[8];           // 8 条腿
    Transform pelvis;                          // 骨盆骨骼
    Vector3 restPelvis;                        // 骨盆在锚点局部空间的静止位置
    Quaternion restRotation;                   // 骨盆相对锚点的静止旋转
    Vector3 restFootCenter;                    // 所有脚静止位置的平均（局部空间）
    Vector3 footCenter;                        // 所有脚当前世界位置的平均
    Vector3 footNormal = Vector3.up;           // 脚平面法线
    Vector3 bodyUp = Vector3.up;               // 身体 up（平滑后）
    Vector3 tiltVelocity;                      // SmoothDamp 的速度缓冲（up）
    Vector3 bodyVelocity;                      // SmoothDamp 的速度缓冲（位置）
    Vector3 groundPoint;                       // 骨盆下方地面点
    Vector3 groundNormal = Vector3.up;         // 地面法线
    float motion;                              // 运动量包络（0~1，用于缩放 bodyFollow）
    float stepTimer;                           // 步态计时器（≤0 时尝试迈一步）
    int nextLeg;                               // 下次轮到哪条腿

    // ======================================================================
    // 初始化
    // ======================================================================
    void Awake()
    {
        Transform[] bones = GetComponentsInChildren<Transform>();

        // 找骨盆骨骼
        pelvis = System.Array.Find(bones, bone => bone.name == "Pelvis");
        if (!pelvis)
        {
            Debug.LogError("Spider Anchor needs a spider model with a Pelvis bone.", this);
            enabled = false;
            return;
        }

        // 记录静止状态：用 InverseTransformPoint/Inverse 转成锚点局部空间
        // 这样锚点旋转/移动时，可以在局部空间恢复"相对锚点的静止形态"
        restPelvis = transform.InverseTransformPoint(pelvis.position);
        restRotation = Quaternion.Inverse(transform.rotation) * pelvis.rotation;

        // 8 条腿：按"左右 × 4 对"命名
        //   slot 0,2,4,6 → 左腿；1,3,5,7 → 右腿
        //   左右各 4 对，命名为 l_foot / r_foot / l_foot.001 / r_foot.001 / ...
        for (int slot = 0; slot < legs.Length; slot++)
        {
            bool left = slot % 2 == 0;
            // pair 偏移：左腿从 0 开始，右腿从 2 开始，保证左右交错
            int pair = (slot / 2 + (left ? 0 : 2)) % 4;
            string footName = (left ? "l_foot" : "r_foot") + (pair == 0 ? "" : $".{pair:000}");
            Transform foot = System.Array.Find(bones, bone => bone.name == footName);

            if (!foot || !foot.parent || !foot.parent.parent)
            {
                Debug.LogError($"Missing leg chain for {footName}.", this);
                enabled = false;
                return;
            }

            legs[slot] = new Leg(foot, transform);
            restFootCenter += legs[slot].restFoot;
        }
        restFootCenter /= legs.Length;
    }

    // ======================================================================
    // 启动：初始化骨盆、脚、脚平面
    // ======================================================================
    void Start()
    {
        PositionPelvis(0f);       // deltaTime=0 走"snap 到地面"分支
        foreach (Leg leg in legs) Plant(leg);   // 每条腿找地面点并瞬移落地
        MeasureFeet();            // 拟合脚平面
    }

    // ======================================================================
    // 输入：驱动锚点移动（本脚本只做"外层移动"，腿由 LateUpdate 处理）
    // ======================================================================
    void Update()
    {
        if (!keyboardControl) return;
        int turn    = Axis(KeyCode.D, KeyCode.RightArrow, KeyCode.A, KeyCode.LeftArrow);
        int forward = Axis(KeyCode.W, KeyCode.UpArrow,    KeyCode.S, KeyCode.DownArrow);
        if (turn != 0)    transform.Rotate(Vector3.up, turn * turnSpeed * Time.deltaTime, Space.World);
        if (forward != 0) transform.position += transform.forward * (forward * moveSpeed * Time.deltaTime);
    }

    static int Axis(KeyCode positive, KeyCode alternatePositive,
                    KeyCode negative, KeyCode alternateNegative)
    {
        return (Input.GetKey(positive) || Input.GetKey(alternatePositive) ? 1 : 0)
             - (Input.GetKey(negative) || Input.GetKey(alternateNegative) ? 1 : 0);
    }

    // LateUpdate：在 Update（锚点移动）之后执行，保证读到的是本帧最终锚点位置
    void LateUpdate() => Animate(Time.deltaTime);

    // ======================================================================
    // 核心动画
    // ======================================================================
    void Animate(float deltaTime)
    {
        if (deltaTime <= 0f) return;

        // ---- ① 骨盆跟随 ----
        PositionPelvis(deltaTime);

        // ---- ② 每腿更新 home / velocity / 状态 ----
        float speed = 0f;        // 平滑后的脚速度（用于算步态周期）
        float anchorSpeed = 0f;  // 原始锚点速度（用于 motion 包络）
        foreach (Leg leg in legs)
        {
            // home = "如果脚粘在身体上，现在应该在哪"（随锚点移动）
            Vector3 home = transform.TransformPoint(leg.restFoot);
            Vector3 movement = Vector3.ProjectOnPlane(home - leg.home, Vector3.up);
            leg.home = home;

            // 单帧移动超过 1 单位 → 视为传送，强制重新落地（避免"脚拉丝"）
            if (movement.sqrMagnitude > 1f)
            {
                Plant(leg);
                continue;
            }

            // 平滑速度：指数衰减（帧率无关）
            Vector3 velocity = movement / deltaTime;
            anchorSpeed = Mathf.Max(anchorSpeed, velocity.magnitude);
            // 速度 > 5 单位/秒视为异常（如传送），清零避免污染预测
            leg.velocity = velocity.sqrMagnitude > 25f ? Vector3.zero :
                Vector3.Lerp(leg.velocity, velocity, 1f - Mathf.Exp(-16f * deltaTime));
            speed = Mathf.Max(speed, leg.velocity.magnitude);

            // 脚在搜索落点 / 超出可达范围 → 恢复；否则推进摆动动画
            if (leg.Seeking || !leg.WithinReach(leg.target))
                RecoverFoot(leg, deltaTime);
            else
                leg.Advance(deltaTime);
        }

        // ---- ③ 步态调度 ----
        // period：基于当前速度计算周期；速度慢 → 用 cycleDuration（上限）
        float period = Mathf.Clamp(strideLength / Mathf.Max(speed, 0.01f), 0.2f, cycleDuration);
        stepTimer = Mathf.Max(-deltaTime, stepTimer - deltaTime);

        if (stepTimer <= 0f)
        {
            // 最多尝试 8 次（8 条腿），找一条需要迈步的
            for (int attempt = 0; attempt < legs.Length; attempt++)
            {
                Leg leg = legs[nextLeg];
                nextLeg = (nextLeg + 1) % legs.Length;    // 轮询

                // error = home - placement：期望位置与落点的水平偏差
                Vector3 error = Vector3.ProjectOnPlane(leg.home - leg.placement, Vector3.up);

                // 正在摆动或正在搜索 → 跳过
                if (leg.Swinging || leg.Seeking) continue;

                // 无需迈步：当前脚还能支撑 AND (误差小 OR 误差在缩小)
                // dot(error, velocity) < 0 → 误差与速度反向 → 误差在缩小 → 不需要迈
                if (leg.CanPlant(leg.target) &&
                    (error.sqrMagnitude < stepDistance * stepDistance
                     || Vector3.Dot(error, leg.velocity) < -0.01f)) continue;

                // ---- 计算预测落点 ----
                // 沿速度方向超前 predictionTime（但不超过周期 60%）
                // lead 限制在 strideLength * 0.6 内
                Vector3 lead = leg.velocity * Mathf.Min(predictionTime, period * 0.6f);
                leg.placement = leg.home + Vector3.ClampMagnitude(lead, strideLength * 0.6f);

                // 射线找地面点；失败则回退到 home
                if (!FindFoothold(leg, leg.placement, out Vector3 destination))
                {
                    if (FindFoothold(leg, leg.home, out destination))
                        leg.placement = leg.home;
                    else
                    {
                        leg.Seeking = true;
                        continue;
                    }
                }

                // 目标与原位置太近 → 不迈
                float distance = Vector3.Distance(leg.target, destination);
                if (distance < 0.01f) continue;

                // 当前脚仍能支撑，且目标点在"脚要远离的方向" → 不迈
                if (leg.CanPlant(leg.target) &&
                    Vector3.Dot(destination - leg.target, leg.velocity) < -0.01f) continue;

                // ---- 开始迈步 ----
                // 抬腿高度按"距离/步长"缩放：迈得远就抬得高
                float lift = stepHeight * Mathf.Clamp01(distance / strideLength);
                // 摆动时长：至少是周期的 swingFraction，或按距离/速度估算
                float duration = Mathf.Max(period * swingFraction, distance / 5f);
                leg.BeginStep(destination, duration, lift);

                // 把下一次迈步推迟 period / 8，保证一帧只迈一条腿
                stepTimer += period / legs.Length;
                break;
            }
        }

        // ---- ④ motion 包络：向 anchorSpeed/moveSpeed 上升，向 0 指数衰减 ----
        motion = Mathf.Max(Mathf.Clamp01(anchorSpeed / Mathf.Max(0.01f, moveSpeed)),
                           motion * Mathf.Exp(-deltaTime / smoothTime));

        // ---- ⑤ IK 求解 ----
        foreach (Leg leg in legs) leg.Solve();

        // ---- ⑥ 重新拟合脚平面 ----
        MeasureFeet();
    }

    // ======================================================================
    // 脚平面拟合：最小二乘
    //   设平面法线 (a, b, 1)，中心在 footCenter
    //   对每点 delta = (dx, dy, dz)：dy = -a*dx - b*dz
    //   正规方程：
    //     [xx xz] [a]   [xy]
    //     [xz zz] [b] = [zy]
    //   解 det = xx*zz - xz*xz
    //       a = (xy*zz - xz*zy) / det
    //       b = (xx*zy - xz*xy) / det
    //   法线 = (-a, 1, -b) 归一化
    // 代码里乘 det 避免除法：(xz*zy - zz*xy, det, xz*xy - xx*zy)
    // ======================================================================
    void MeasureFeet()
    {
        footCenter = Vector3.zero;
        foreach (Leg leg in legs) footCenter += leg.FootPosition;
        footCenter /= legs.Length;

        float xx = 0f, xz = 0f, zz = 0f, xy = 0f, zy = 0f;
        foreach (Leg leg in legs)
        {
            Vector3 delta = leg.FootPosition - footCenter;
            xx += delta.x * delta.x;
            xz += delta.x * delta.z;
            zz += delta.z * delta.z;
            xy += delta.x * delta.y;
            zy += delta.z * delta.y;
        }
        float determinant = xx * zz - xz * xz;
        // 行列式退化（脚共线）→ 回退到地面法线
        footNormal = determinant > 0.0001f
            ? new Vector3(xz * zy - zz * xy, determinant, xz * xy - xx * zy).normalized
            : groundNormal;
    }

    // ======================================================================
    // 骨盆定位
    // ======================================================================
    void PositionPelvis(float deltaTime)
    {
        // neutral：锚点变换后的静止骨盆位置
        Vector3 neutral = transform.TransformPoint(restPelvis);

        // bias：脚中心相对"静止脚中心"的水平偏移
        // shift：体重跟随偏移（限制在 strideLength * 0.5 内）
        //   乘 bodyFollow * motion → 站着不动时 shift = 0
        Vector3 bias  = Vector3.ProjectOnPlane(footCenter - transform.TransformPoint(restFootCenter), Vector3.up);
        Vector3 shift = Vector3.ClampMagnitude(bias, strideLength * 0.5f) * (bodyFollow * motion);
        Vector3 desired = neutral + shift;

        // 向下射线找地面
        if (TraceFloor(desired, out RaycastHit hit))
        {
            groundPoint  = hit.point;
            groundNormal = hit.normal;
        }
        else
        {
            // 无地面 → 用中立位置正下方 clearance 处
            groundPoint  = neutral - Vector3.up * clearance;
            groundNormal = Vector3.up;
        }

        // ---- 计算身体 up 目标 ----
        // lean：地面法线 y 在 [0.85, 1] 区间内的"平地程度"
        float lean = Mathf.InverseLerp(0.85f, 1f, groundNormal.y);
        // up = 脚平面法线 与 地面法线 的混合（3.5:6.5 权重）
        //      + shift 的水平分量（身体向移动方向倾斜）
        Vector3 up = (Vector3.Lerp(footNormal, groundNormal, 0.35f) + shift * (0.4f * lean)).normalized;

        // ---- 垂直高度 ----
        // supportHeight：脚中心到"地面平面"的有符号距离（沿 footNormal 投影）
        //   除以 footNormal.y 使"沿法线距离"换算到"沿 y 轴距离"
        float supportHeight = Vector3.Dot(footCenter - groundPoint, footNormal)
                              / Mathf.Max(0.5f, footNormal.y);

        // desired.y = 地面 y + clearance（按地面倾斜换算到 y 轴）
        //            + 支撑高度（限制在 0~stepHeight）
        desired.y = groundPoint.y + clearance / groundNormal.y
                    + Mathf.Clamp(supportHeight, 0f, stepHeight);

        if (deltaTime == 0f)
        {
            // 初始化（Start 调用）：snap，不 damp
            bodyUp = groundNormal;
            desired.y = groundPoint.y + clearance / groundNormal.y;
        }
        else
        {
            // 平滑：up 无速度限制；位置最多 4 单位/秒
            bodyUp  = Vector3.SmoothDamp(bodyUp, up, ref tiltVelocity, smoothTime, Mathf.Infinity, deltaTime);
            desired = Vector3.SmoothDamp(pelvis.position, desired, ref bodyVelocity, smoothTime, 4f, deltaTime);
        }

        // ---- 应用 ----
        // 最终旋转 = FromToRotation(up → bodyUp) * 锚点旋转 * 骨盆局部旋转
        //   · FromToRotation 贡献"身体倾斜"
        //   · transform.rotation 跟随锚点
        //   · restRotation 保持骨盆在锚点局部空间的相对朝向
        pelvis.SetPositionAndRotation(desired,
            Quaternion.FromToRotation(Vector3.up, bodyUp) * transform.rotation * restRotation);
    }

    // ======================================================================
    // 向下射线找地面：从 point 上方 3 单位打到 point 下方 5 单位
    //   起点 y = max(锚点y, 骨盆y) + 3（防止 point 本身在地面下方）
    //   距离 8 单位
    //   法线 y > 0.55（约 56° 以内才认为是可行走面）
    // ======================================================================
    bool TraceFloor(Vector3 point, out RaycastHit hit)
    {
        point.y = Mathf.Max(transform.position.y, pelvis.position.y) + 3f;
        return Physics.Raycast(point, Vector3.down, out hit, 8f, groundMask, QueryTriggerInteraction.Ignore)
            && hit.normal.y > 0.55f;
    }

    // ======================================================================
    // 让脚在 home 处落地（用于初始化、传送恢复）
    // ======================================================================
    void Plant(Leg leg)
    {
        leg.Seeking = !FindFoothold(leg, leg.home, out Vector3 point);
        leg.Plant(point);
    }

    // ======================================================================
    // 恢复：脚超出可达范围或找不到落点时，缓慢朝 home 靠近
    // ======================================================================
    void RecoverFoot(Leg leg, float deltaTime)
    {
        bool found = FindFoothold(leg, leg.home, out Vector3 destination);
        leg.placement = leg.home;
        leg.ReachTowards(destination, deltaTime, found);
    }

    // ======================================================================
    // 找落点：三级回退
    //   ① 直接在 placement 处找
    //   ② 如果 placement 在"上坡方向悬空"（下坡侧），从 placement 往回沿 uphill 找
    //   ③ 从髋到 placement 的方向往回找
    //   ④ 兜底：髋到 placement 的 70% 位置，下方 stepHeight
    // ======================================================================
    bool FindFoothold(Leg leg, Vector3 placement, out Vector3 point)
    {
        // ① 直接找
        if (TryPlantAt(leg, placement, out point)) return true;

        // ② 上坡方向回退
        Vector3 uphill = Vector3.ProjectOnPlane(-groundNormal, Vector3.up).normalized;
        float overhang = Vector3.Dot(placement - groundPoint, uphill);
        if (overhang > 0f)
        {
            // placement 在 groundPoint 的"下坡侧" → 从 placement 沿 uphill 往回找
            for (int sample = 1; sample <= 12; sample++)
            {
                Vector3 rim = placement - uphill * (overhang * sample / 12f);
                if (TryPlantAt(leg, rim, out point)) return true;
            }
        }

        // ③ 从髋到 placement 方向回退
        Vector3 origin = leg.HipPosition;
        Vector3 stride = Vector3.ProjectOnPlane(placement - origin, Vector3.up);
        for (int sample = 1; sample <= 8; sample++)
        {
            Vector3 candidate = origin + stride * (1f - sample * 0.08f);
            if (TryPlantAt(leg, candidate, out point)) return true;
        }

        // ④ 兜底：髋到 placement 的 70% 位置，y 取地面/骨盆下方较低者
        point = origin + stride * 0.7f;
        point.y = Mathf.Max(groundPoint.y, pelvis.position.y - clearance) - stepHeight;
        return false;
    }

    // ======================================================================
    // 在 candidate 处尝试落地：
    //   · 向下射线命中
    //   · 髋到点距离在可达范围（CanPlant）
    //   · 点到 groundPoint 平面的有符号距离 ∈ [-0.75, 0.95]（不越过地面太多）
    // ======================================================================
    bool TryPlantAt(Leg leg, Vector3 candidate, out Vector3 point)
    {
        bool hitFloor = TraceFloor(candidate, out RaycastHit hit);
        point = hit.point;
        if (!hitFloor || !leg.CanPlant(point)) return false;
        float planeError = Vector3.Dot(point - groundPoint, groundNormal);
        return planeError >= -0.75f && planeError <= 0.95f;
    }

    // ======================================================================
    // 单腿运行时
    // ======================================================================
    sealed class Leg
    {
        readonly Transform hip, knee, foot;
        readonly Quaternion restHip, restKnee;
        readonly float upperLength, lowerLength;
        readonly Transform anchor;
        readonly Vector3 restAxis;    // 锚点局部空间的"髋→脚"方向（静止）
        readonly Vector3 restBend;    // 锚点局部空间的"弯曲方向"（静止）
        public readonly Vector3 restFoot;   // 锚点局部空间的静止脚位置

        public Vector3 home;         // "如果脚粘在身体上"的当前位置（随锚点移动）
        public Vector3 placement;    // 上次决定的落地目标（世界空间锁定）
        public Vector3 velocity;     // 平滑后的脚速度
        public Vector3 target;       // 当前实际脚位置（IK 目标）

        Vector3 start;               // 摆动起点（= 上一次 target）
        Vector3 end;                 // 摆动终点（= placement）
        float duration;              // 摆动时长
        float elapsed;               // 已摆动时间
        float height;                // 抬腿高度

        public bool Swinging => elapsed < duration;   // 正在摆动
        public bool Seeking { get; set; }             // 正在搜索落点
        public Vector3 HipPosition => hip.position;
        public Vector3 FootPosition => foot.position;

        public Leg(Transform footBone, Transform anchor)
        {
            foot = footBone;
            this.anchor = anchor;
            knee = foot.parent;
            hip = knee.parent;

            restHip    = hip.localRotation;
            restKnee   = knee.localRotation;
            home       = foot.position;
            restFoot   = anchor.InverseTransformPoint(home);   // 锚点局部空间
            upperLength = Vector3.Distance(hip.position, knee.position);
            lowerLength = Vector3.Distance(knee.position, foot.position);

            // 记录静止时的"伸直方向"与"弯曲方向"（锚点局部空间）
            restAxis = anchor.InverseTransformDirection(home - hip.position).normalized;
            restBend = Vector3.ProjectOnPlane(
                anchor.InverseTransformDirection(knee.position - hip.position), restAxis).normalized;
        }

        // 开始摆动
        public void BeginStep(Vector3 destination, float seconds, float lift)
        {
            start    = target;
            end      = destination;
            duration = seconds;
            elapsed  = 0f;
            height   = lift;
        }

        // 瞬时落地（用于初始化、传送恢复）
        public void Plant(Vector3 point)
        {
            placement = home;
            target    = point;
            velocity  = Vector3.zero;
            duration  = 0f;
            Solve();
        }

        // 能否在 point 处落地（严格：0.94 × 总长）
        public bool CanPlant(Vector3 point)
        {
            Vector3 delta = point - hip.position;
            float distance = delta.magnitude;
            return distance <= (upperLength + lowerLength) * 0.94f
                && distance >= Mathf.Abs(upperLength - lowerLength) + 0.2f
                && Vector3.Dot(delta, anchor.TransformDirection(restAxis)) > 0.15f;
        }

        // 是否在可达范围内（宽松：0.98 × 总长）
        public bool WithinReach(Vector3 point)
        {
            Vector3 delta = point - hip.position;
            float distance = delta.magnitude;
            return distance < (upperLength + lowerLength) * 0.98f
                && distance > Mathf.Abs(upperLength - lowerLength) + 0.08f
                && Vector3.Dot(delta, anchor.TransformDirection(restAxis)) > -0.05f;
        }

        // 缓慢朝 point 靠近（恢复用）
        public void ReachTowards(Vector3 point, float deltaTime, bool found)
        {
            duration = 0f;
            target = Vector3.MoveTowards(target, point, 5f * deltaTime);
            Seeking = !found || target != point;
        }

        // 摆动推进
        public void Advance(float deltaTime)
        {
            if (!Swinging) return;
            elapsed += deltaTime;
            float progress = Mathf.Clamp01(elapsed / duration);
            // 水平：SmoothStep 缓入缓出
            // 垂直：4 * p * (1-p) * height 是抛物线（两端 0，中间 height）
            target = Vector3.Lerp(start, end, Mathf.SmoothStep(0f, 1f, progress))
                   + Vector3.up * (4f * progress * (1f - progress) * height);
        }

        // ==================================================================
        // 两骨骼解析 IK
        //   ① 重置到静止局部旋转
        //   ② 计算 axis = target - hip，bend = 把静止弯曲方向旋到新轴
        //   ③ 余弦定理求 along（上段在轴上的投影）和 rise（垂直分量）
        //   ④ 用 FromToRotation 旋转骨骼朝向
        // ==================================================================
        public void Solve()
        {
            hip.localRotation  = restHip;
            knee.localRotation = restKnee;

            Vector3 axis = target - hip.position;
            float distance = Mathf.Clamp(axis.magnitude,
                Mathf.Abs(upperLength - lowerLength) + 0.0001f,
                upperLength + lowerLength - 0.0001f);
            axis.Normalize();

            // 弯曲方向：把"静止弯曲方向"按"静止轴→新轴"的旋转映射过去
            Vector3 bend = Quaternion.FromToRotation(
                anchor.TransformDirection(restAxis), axis)
                * anchor.TransformDirection(restBend);

            // 余弦定理：
            //   along = (L1² - L2² + d²) / (2d)
            //   rise  = sqrt(L1² - along²)
            float along = (upperLength * upperLength - lowerLength * lowerLength
                           + distance * distance) / (2f * distance);
            float rise = Mathf.Sqrt(Mathf.Max(0f, upperLength * upperLength - along * along));

            // 上段向量 = 沿轴 + 垂直轴
            Vector3 upper = axis * along + bend * rise;

            // 把"当前骨骼朝向"旋转到"目标方向"
            hip.rotation  = Quaternion.FromToRotation(knee.position - hip.position, upper)
                          * hip.rotation;
            // 下段朝向 = 从髋到脚的目标向量 - 上段向量
            knee.rotation = Quaternion.FromToRotation(foot.position - knee.position,
                                                      axis * distance - upper)
                          * knee.rotation;
        }
    }
}