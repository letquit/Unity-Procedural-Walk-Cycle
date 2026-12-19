# ProcSpiderBlockoutSKM 多足程序化动画 · Unity 实现提示词

在当前项目的 Codex 对话中发送下面这段话即可。也可以把「实现任务」至文末直接复制给能操作 Unity 的编程助手。

> 请读取 Docs/ProcSpiderBlockoutSKM-Unity-Prompt.md，按「实现任务」完成全部阶段。使用 MCP for Unity 实际搭建、运行和验证新场景，每阶段通过验收后继续。最后用中文给出场景入口、操作方法、调参位置和验证结果。

## 实现任务

在 Unity-Procedural-Walk-Cycle 项目中，用 C# 和 Animation Rigging 为 `ProcSpiderBlockoutSKM` 实现可玩的八足程序化行走示例。按教程效果实现世界空间锁足、交替四足步态、预测落点、贴地、骨盆随动和腹部惯性。腿数量与分组由配置决定，后续可换成四足或六足。交付能直接进入 Play Mode 操作的场景和已绑定的角色 Prefab。

### 1. 从上一期工程建立独立示例

- 先通过 MCP 读取 `mcpforunity://instances`、`mcpforunity://project/info` 和 `mcpforunity://editor/state`，确认项目、当前场景、编译状态与工具可用性。工程基线为 Unity 6000.6.4f1、Animation Rigging 6.6.0、MCP for Unity 10.3.0。使用已安装的包。
- 读 `Assets/Scenes/SpiderWalkCycle.unity`、`Assets/Scripts/SpiderWalkCycle.cs` 和 `Assets/Scripts/SpiderDemoCamera.cs`。复用上一期的移动锚点思路、相机和地面素材。旧脚本按 `l_foot`、`r_foot` 寻骨，用 `nextLeg` 轮询并在 `LateUpdate` 手算两骨 IK。新角色只挂新驱动，保留旧场景作为对照。
- 新建 `Assets/Scenes/ProcSpiderWalk.unity` 和 `Assets/Prefabs/ProcSpider.prefab`。实例化 `Assets/Meshs/ProcSpiderBlockoutSKM.fbx`，所有绑定做在实例或外层 Prefab。重复执行时复用已有的示例对象和约束。按实际模型尺寸布置平地、斜坡、低台阶、碰撞体、灯光及能看全八足的跟随相机。
- 用独立 Anchor 承担移动与偏航。W/S 前后，A/D 横移，Q/E 原地转向，允许斜向移动。用中心地面探测或已有移动逻辑让 Anchor 能上下坡和台阶。动画读取 Anchor 的实际位移，手动拖动也能触发步态。把骨盆的视觉起伏留在模型层。

**验收**　确认新场景中只有一个受控角色，镜头能看见足尖。先核对下节骨链与比例，再开始绑定。

### 2. 搭建骨盆和八条腿的约束

字幕使用 UE Control Rig 的 Full Body IK，以 Pelvis 为根，控制骨盆和八个足尖。Unity 采用 **Animator + RigBuilder + 骨盆控制 + 每腿一个 ChainIKConstraint**。Animator 为 Rig 提供求值环境。内置 Animator IK 的 AvatarIKGoal 只有左右手脚四个目标，无法描述这八条 Generic 腿。Chain IK 使用 FABRIK，独立解各腿，身体协调由 C# 负责。UE 的链深度和子迭代次数只用于理解原意。

通过 MCP 检查导入资产和实例的真实层级。当前 FBX 为 Generic / NoAvatar，资产上没有 Animator。保留 Generic，在同一个模型根节点添加 Animator 和 RigBuilder，关闭 Root Motion，核实 Rig 实际求值。骨骼层级如下，后缀要接在完整腿名后面。

~~~text
ProcSpiderBlockoutSKM/Armature/Root/Pelvis
  Head
  Abdomen
  Leg1_L → Leg1_L.001 → Leg1_L.002 → Leg1_L.003 → Leg1_L.004
  其余七条腿同构，编号 1 至 4 从前到后，L 为左，R 为右
~~~

1. 在 Animator 根下创建与 Armature 平级的控制层级。RigBuilder 按 BodyRig、LegRig 的顺序注册两个 Rig。控制目标放在骨骼链外，避免父子反馈。PelvisTarget 初始世界位姿对齐 Pelvis，足端 Target 对齐各自的 .004。
2. BodyRig 用单源 MultiParentConstraint 驱动 Pelvis，源权重和约束权重为 1，初始位姿对齐后关闭位置与旋转偏移。腹部可用单源 MultiRotationConstraint 单独控制旋转。先验证骨盆，再启用足部。
3. LegRig 为每条腿建立 ChainIKConstraint。以左前腿为例，Root = `Leg1_L.001`，Tip = `Leg1_L.004`，包含中间的 .002 和 .003。保留最内侧短连接骨 `Leg1_L` 随骨盆走。末端 .004 是教程专设的接触点。此三段链是对 UE 优先求解末三段的近似，先用单腿验证弯折，再铺到八腿。
4. 每腿分配独立 Target。Weight 和 Chain Rotation Weight 设 1，Tip Rotation Weight 设 0，关闭 Maintain Target Offset。按实际末端误差调 Tolerance 和 Max Iterations。Chain IK 依赖初始弯曲姿态，检查左右镜像和接近伸直时的弯折方向。
5. 绑定阶段缓存骨骼引用、静止局部位姿与各段长度。把腿和分组序列化，检查重复、缺失、断链、索引越界，报错指出具体腿名。正常帧只读缓存。采用 Animator 的常规更新模式，在 Anchor 移动后、动画图求值前写好全部控制目标，求值后只读足尖做验证。

**验收**　暂停步态，单独移动左前 Target，确认 .004 跟随且其余七腿稳定。平移 PelvisTarget 时，可达范围内的八个足尖仍停在原世界点。恢复初始目标后再启用调度。

### 3. 实现锁足与分组步态

每条腿至少保存下列状态。静止姿势在首次 IK 前采样，参考点始终由未叠加身体晃动的 Anchor 重建。

| 字段 | 含义 |
|---|---|
| restLocal / homeWS | 静止足尖相对 Anchor 的局部点，以及本帧 Anchor.TransformPoint(restLocal) |
| plantedWS | 上一次已经踩实的世界落点 |
| startWS / endWS | 本步起点和选定的落点，起步时一次写入 |
| startTime / endTime | 本步开始和结束时间，单位为秒 |
| outputWS | 本帧写给 IK Target 的世界位置 |

初始化时在每个 homeWS 找地，令 plantedWS、startWS、endWS、outputWS 指向同一点。支撑期每帧把 Target.position 写回 plantedWS，即便其父对象随角色移动也要锁在世界位置。瞬移或重新启用时重置足点、速度与弹簧历史。

八足预设严格按下面的顺序配置。通用调度器只读取配置。

| 顺序 | 0 | 1 | 2 | 3 | 4 | 5 | 6 | 7 |
|---|---|---|---|---|---|---|---|---|
| 腿 | L1 | R1 | L2 | R2 | L3 | R3 | L4 | R4 |
| 组 | A | B | B | A | A | B | B | A |

- A 组 `[0, 3, 4, 7]` 与 B 组 `[1, 2, 5, 6]` 每隔 **0.25 秒**交替触发一次，同一组每 0.50 秒轮到一次。单腿摆动 **0.28 秒**，保留教程约 0.03 秒的组间重叠。两个时间参数独立可调。按经过的时间跨越节拍触发，保留余数。
- 每帧先结算到期步，把 endWS 提交给 plantedWS。仅空闲腿可起步。触发来源为本帧轮到该组，或 homeWS 与上次落点的距离超过兜底阈值。两种触发共用一次起步逻辑，正在摆动的腿保持原轨迹。用已提交的终点比较距离，旧 startWS 会导致刚着地又连跳。
- 到拍时先算新落点。与 plantedWS 几乎重合就跳过空步。急停后仍允许离开静止位置的腿分批归位。超距补步只影响该腿，保持全局节拍，后续自然归组。

**验收**　匀速直行时依次看到左一、右二、左三、右四一起迈出，随后轮到另外四条。停稳后足尖静止。原地转向时，homeWS 随 Anchor 旋转，外侧腿能换脚。

### 4. 预测落点、探地和抬脚

以下初值按 UE 厘米换算为 Unity 米，竖直轴从 Z 转成 Y。实例等比缩放时，距离、速度和误差容限随尺寸调整，时间保持秒。将参数暴露在 Inspector。

~~~text
v = Anchor 的实际世界速度，投影到移动平面
remaining = max(0, endTime - now)
lead = ClampMagnitude(v × leadSeconds, maxLead)
candidate = homeWS + v × remaining + lead
endWS = 对 candidate 做地面检测得到的落点

t = Clamp01((now - startTime) / max(endTime - startTime, epsilon))
d = Distance(startWS, endWS)
lift = maxLift × InverseLerp(minLiftDistance, fullLiftDistance, d)
outputWS = Lerp(startWS, endWS, t) + up × lift × liftCurve.Evaluate(t)
~~~

- 起步时先设 startWS = plantedWS、startTime = now、endTime = now + swingDuration，再算 remaining。默认 leadSeconds = 1 秒以表达字幕中截断速度向量的做法，maxLead = 0.50 米。第一项预测落地时角色走了多远，第二项让脚落在身体前方。每步锁定一次 endWS，支持后退与横移。
- 沿稳定的 Anchor.up，从 candidate 上方 3.5 米射向下方 3.5 米，射线全长 7 米。用 Physics.Raycast、地面 LayerMask 和 QueryTriggerInteraction.Ignore 排除自身与触发器。命中取 hit.point，未命中沿用预测点并标记失地。启用调试绘制时区分命中与失地。
- liftCurve 使用平滑 AnimationCurve，关键点为 (0,0)、(0.5,1)、(1,0)。minLiftDistance = 0.20 米，fullLiftDistance = 3.50 米，maxLift = 1.00 米。按实际起终点距离决定高度，急停后仍能抬脚归位。t 到 1 精确落地。
- 字幕后段把距离兜底阈值调到 3.00 米。Unity 额外检查每腿可达性。用预计落地时的链根和各段总长评估候选点，预留弯曲余量。越界时先缩短前伸或向内收落点并重新探地，支撑腿即将过伸时允许提前补步。保留已锁定的支撑点直到起步。
- 重点看第三对腿。原尺寸下，.001 至 .004 的三段总长约 3.554 米，静止直线距离约 3.069 米，已用约 86.35% 的长度。字幕结尾作者在精模上加长并预弯了这对腿。当前 Blockout 先调每腿落点内收量、步幅和可达余量，保持骨长。

**验收**　慢走时步幅和抬脚高度一起变小。横移、急停和快速转向时检查第三对腿，记录实际 Tip 与 Target 的距离。支撑阶段同时检查真实足尖和目标，辨别求解误差与目标滑移。

### 5. 骨盆、坡面和腹部惯性

1. 先计算所有腿的 outputWS，再求均值。教程后段把高度重新纳入平均并单独平滑。Unity 采用保留静止净空的偏移法，令 `中心偏移 = 平均(outputWS) − 平均(homeWS)`，叠加到 Anchor 重建的静止骨盆世界位置，跟随权重从 0.5 开始。单独平滑 Y，避免抬脚时身体猛跳。
2. 按移动速度归一化，参考满速 6 米/秒，按示例控制器实际速度校准。加入轻微下沉、约 5° 的前倾，以及各轴频率有差异的连续微噪声。字幕最后的下沉数字有转录歧义，从小幅度开始，按实际离地间隙调节。位置与转向用带阻尼的弹簧实现轻微滞后，所有偏移都以静止姿势为基准。
3. 从 Anchor 中心上方 4 米向下检测 8 米。用 Quaternion.FromToRotation(anchor.up, hit.normal) 计算坡面旋转增量，独立平滑该增量，再与角色朝向、静止骨骼朝向和身体前倾合成。保留玩家偏航。失地时平滑恢复。上下坡看俯仰，侧坡看横滚。
4. Abdomen 以骨盆最终姿势和自身静止相对旋转推算目标世界朝向，再加一层独立弹簧滞后。保留腹部局部连接位置。提供身体跟随、噪声、坡面对齐和腹部滞后的独立权重，方便逐项观察。

**验收**　平地静止时足尖稳定，启停有轻微惯性。跨越坡顶时身体逐渐转平，转身后腹部稍晚回正。关闭身体效果后，锁足与步态仍能独立工作。

### 6. 用 MCP 完成运行验证并交付

- 每次写入脚本后等待编译与域重载结束，用 read_console 检查新增错误，再挂组件。用 MCP 回读 RigBuilder 层顺序、八套 Root / Tip / Target 和实际对象引用。可用一次性编辑器操作完成批量绑定，运行时只保留动画逻辑。
- 用可关闭的 Gizmos 区分 A/B 组、homeWS、plantedWS、endWS、outputWS、实际 Tip、探地射线和地面法线。选中单腿可查看触发原因、摆动进度及链长使用比例。
- 进入 Play Mode，依次验证静止、起步、直行、倒退、左右横移、急停、原地转向、上下坡、侧坡和台阶。通过可重复的移动输入或测试驱动采样多个时刻，给出至少一次 A/B 起步时间、支撑期足尖漂移、第三对腿最大末端误差与控制台结果。用正侧面或斜上方截图展示效果。
- 保存新场景和 Prefab，重新加载检查绑定。用中文列出改动文件、操作键位、实际参数、验证结果和仍需调节的情况。对无法运行的项目写明阻塞原因与已完成的检查。

### 字幕回查索引

原文为 `Step_by_step_Procedural_Animation_-_FULL_TUTORIAL.md`，行号包含空行。按最终修正实现，以下行号便于回看作者的调试过程。

| 原文行号 | 对应内容 |
|---|---|
| 145–535 | Full Body IK、末端辅助骨、短连接骨及优先求解链 |
| 2399–2949 | 摆腿曲线、落地连跳与比较点修正 |
| 3041–3835 | 分组节拍及最终索引纠正 |
| 4049–4699 | 速度预测、额外前伸、按步幅调节高度 |
| 4801–5835 | 身体弹簧、噪声、腹部、距离阈值及摆腿时长 |
| 5851–6511 | 第三对腿、足端均值、地面检测、恢复高度跟随 |
| 6521–7085 | 坡面法线、平滑旋转增量、精模腿长修正 |
