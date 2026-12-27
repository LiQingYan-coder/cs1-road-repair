// Road Repair 灾后自动修路 —— 城市天际线1 mod（为本机 1.21.2-f5 写，2026-12-20）
//
// 用户要求（2026-12-20 11:2x）：灾难把路弄坏后不想一条条手动点，让灾难救援单位的车自动去修；
// 修的时候「停一会，和救人一样」；照原版扣修路的钱。
//
// 原版机制（反汇编核过）：
//   RoadBaseAI.CollapseSegment(segment, ref data, group, demolish=false)：给路段打 NetSegment.Flags.Collapsed(8)，
//   路段问题设成 StructureDamaged | FatalProblem，两侧分区块打 ZoneBlock.FLAG_COLLAPSED(4)，刷新渲染和颜色。
//   原版没有任何地方清 Collapsed(8)（扫过全部 IL），只能玩家重铺。
// 本 mod 的修法 = 按上面的逆操作：清 Collapsed、清两项问题、清分区块的 4、UpdateSegment/UpdateNode 让车道和寻路重算。
// 派车：从最近的灾难救援单位（DisasterResponseBuildingAI）派一辆它自己的车（VehicleManager.CreateVehicle + SetSource），
//   目标设成坏路旁边最近的一栋楼（DisasterResponseVehicleAI.SetTarget 只接受楼），车开到坏路 60 米内就停下（Harmony 前缀
//   截住它的逐帧 SimulationStep），开警灯，停够「施工时长」后修好路、扣钱、让车回站。附近没有救援单位或派车失败，超时后直接修。
//
// 0.2.0（用户 2026-12-27：「灾难救援的直升机也要能去修受损的铁路」）：
//   铁路（TrainTrackBaseAI，含单轨 MonorailTrackAI；高架/地面地铁 MetroTrackBaseAI）的 CollapseSegment（_ALL.cs 341995）只打 Collapsed(8)
//   + StructureDamaged|FatalProblem、刷渲染，不碰分区块 → 修法同一个 Repair（逆操作）。
//   铁轨边上车一般开不过去，所以铁路派**直升机**：灾难救援单位（DisasterResponseBuildingAI.m_helicopterCount）或灾难直升机场
//   （HelicopterDepotAI 且 service = Disaster）派一架 DisasterResponseCopterAI。先 SetTarget(轨道旁最近的楼) 让原版寻路、起飞出库；
//   出库后前缀 DisasterResponseCopterAI.SimulationStep(6 参数，434386 起)整段接管：升到巡航高度直飞轨道中点上空，
//   降到悬停高度，悬停「施工时长」后修好、扣钱，SetTarget(0) 交还原版回站。不交还就不会走原版那句「目标楼没塌就 SetTarget(0)」。
//   旋翼转速 = m_swayVelocity.y（原版 HelicopterAI 0→10），接管时保持 10。
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Xml.Serialization;
using CitiesHarmony.API;
using ColossalFramework;
using ColossalFramework.IO;
using ColossalFramework.Math;
using ColossalFramework.UI;
using HarmonyLib;
using ICities;
using UnityEngine;

namespace RoadRepair
{
    static class UIx
    {
        static void Split(string s, out string main, out string tip)
        {
            int i = s.IndexOf('（'); if (i < 0) i = s.IndexOf('(');
            if (i > 0) { main = s.Substring(0, i).TrimEnd(); tip = s.Substring(i).Trim('（', '）', '(', ')', ' '); } else { main = s; tip = ""; }
        }
        static void Wide(UILabel l) { if (l == null) return; l.wordWrap = false; l.autoSize = true; }
        public static object Slider(UIHelperBase g, string label, float min, float max, float step, float val, OnValueChanged cb)
        {
            string main, tip; Split(label, out main, out tip);
            string fmt = step < 0.1f ? "0.00" : step < 1f ? "0.0" : "0";
            UILabel lbl = null;
            var sl = g.AddSlider(main, min, max, step, val, v => { cb(v); if (lbl != null) lbl.text = main + "　【" + v.ToString(fmt) + "】"; }) as UISlider;
            if (sl != null)
            {
                sl.tooltip = tip.Length > 0 ? tip : main;
                lbl = sl.parent != null ? sl.parent.Find<UILabel>("Label") : null;
                if (lbl != null) { Wide(lbl); lbl.text = main + "　【" + val.ToString(fmt) + "】"; lbl.tooltip = sl.tooltip; }
            }
            return sl;
        }
        public static object Check(UIHelperBase g, string label, bool val, OnCheckChanged cb)
        {
            string main, tip; Split(label, out main, out tip);
            var c = g.AddCheckbox(main, val, cb) as UICheckBox;
            if (c != null) { if (tip.Length > 0) c.tooltip = tip; Wide(c.label); }
            return c;
        }
    }

    public class Mod : IUserMod
    {
        public string Name => "Road Repair 灾后自动修路 0.3.1";
        public string Description => "灾难弄坏的路，由灾难救援单位派车去修：车开到现场停一会儿，修好后扣修路费、回站。弄坏的铁路派救援直升机飞过去悬停抢修。卡在停机坪上空不落地的救援直升机会自动回收，让基地补新机。";
        static Settings s => Settings.I;

        public void OnEnabled() { Settings.Load(); HarmonyHelper.DoOnHarmonyReady(Patcher.Apply); }
        public void OnDisabled() { if (HarmonyHelper.IsHarmonyInstalled) Patcher.Remove(); }

        public void OnSettingsUI(UIHelperBase helper)
        {
            var g = helper.AddGroup("灾后自动修路（改完即时生效）");
            UIx.Check(g, "启用自动修路", s.Enabled, b => { s.Enabled = b; Settings.Save(); });
            UIx.Check(g, "派灾难救援车去修（关掉 = 不派车，坏了一段时间后直接修好）", s.UseVehicle, b => { s.UseVehicle = b; Settings.Save(); });
            UIx.Slider(g, "路坏了多久后开始派车（模拟帧，60≈1 秒常速；默认 600）", 0f, 6000f, 60f, s.DelayFrames, v => { s.DelayFrames = v; Settings.Save(); });
            UIx.Slider(g, "车到现场后施工多久（模拟帧；默认 900≈15 秒常速）", 60f, 6000f, 60f, s.WorkFrames, v => { s.WorkFrames = v; Settings.Save(); });
            UIx.Slider(g, "救援单位最远派车距离（米；默认 2000）", 200f, 8000f, 100f, s.MaxDistance, v => { s.MaxDistance = v; Settings.Save(); });
            UIx.Slider(g, "同时修路的车最多几辆（全城；默认 8）", 1f, 40f, 1f, s.MaxJobs, v => { s.MaxJobs = v; Settings.Save(); });
            UIx.Check(g, "修路扣钱（按原版铺这段路的价格）", s.ChargeCost, b => { s.ChargeCost = b; Settings.Save(); });
            UIx.Slider(g, "修路费占原版铺路价的 %（默认 100）", 0f, 200f, 5f, s.CostPct, v => { s.CostPct = v; Settings.Save(); });
            UIx.Check(g, "没有救援单位或派车失败时，超时后直接修（不然就一直等车）", s.Fallback, b => { s.Fallback = b; Settings.Save(); });
            UIx.Slider(g, "直接修的超时（模拟帧；默认 6000≈100 秒常速）", 600f, 30000f, 300f, s.FallbackFrames, v => { s.FallbackFrames = v; Settings.Save(); });
            UIx.Check(g, "也修人行道和步行桥（不只汽车路）", s.Pedestrian, b => { s.Pedestrian = b; Settings.Save(); });
            var r = helper.AddGroup("铁路（0.2.0：派灾难救援直升机）");
            UIx.Check(r, "也修铁路（默认开：火车轨道、单轨、地面/高架地铁轨道）", s.Rail, b => { s.Rail = b; Settings.Save(); });
            UIx.Check(r, "铁路派直升机去修（默认开；关掉 = 不派，超时后直接修）", s.RailHeli, b => { s.RailHeli = b; Settings.Save(); });
            UIx.Slider(r, "直升机巡航高度 米（默认 60：离地面/轨道的高度，取高的那个）", 20f, 200f, 5f, s.HeliCruise, v => { s.HeliCruise = v; Settings.Save(); });
            UIx.Slider(r, "抢修时悬停高度 米（默认 12：轨道上方）", 4f, 60f, 1f, s.HeliHover, v => { s.HeliHover = v; Settings.Save(); });
            UIx.Slider(r, "直升机飞行速度 米/秒（默认 30 ≈ 108 km/h；常速下）", 5f, 80f, 1f, s.HeliSpeed, v => { s.HeliSpeed = v; Settings.Save(); });
            UIx.Slider(r, "直升机最远派出距离 米（默认 6000）", 500f, 15000f, 250f, s.HeliMaxDistance, v => { s.HeliMaxDistance = v; Settings.Save(); });
            var k = helper.AddGroup("卡住的救援直升机 / 救援车（0.3.0：原版直升机要「停住 + 不在起降飞行 + 旋翼停转」才会退场，落不下去就会一直悬在停机坪上空占着编制）");
            UIx.Check(k, "自动处理卡住的灾难救援直升机（默认开：先解除它的目标，还不动就回收，基地会按配额补一架新的——等于替你手动删车）", s.StuckFix, b => { s.StuckFix = b; Settings.Save(); });
            UIx.Slider(k, "卡住判定 秒（默认 60：水平位置、任务状态、目标楼、救援进度四样这么久一点没变才算卡住；按常速模拟秒算，上下晃不算在干活）", 10f, 600f, 5f, s.StuckSeconds, v => { s.StuckSeconds = v; Settings.Save(); });
            UIx.Slider(k, "算「动了」的水平位移 米（默认 8：只看水平，垂直上下晃不算）", 1f, 50f, 1f, s.StuckMoveM, v => { s.StuckMoveM = v; Settings.Save(); });
            UIx.Check(k, "也管地面的灾难救援车（默认关：它们堵在路上通常是正常的，原版自己会收）", s.StuckCars, b => { s.StuckCars = b; Settings.Save(); });
            UIx.Check(k, "也管其他服务直升机：救护 / 消防 / 警用（默认关：它们同样有「旋翼不停就不退场」的机制，发现同样毛病再打开）", s.StuckOtherCopters, b => { s.StuckOtherCopters = b; Settings.Save(); });
            var o = helper.AddGroup("其他");
            o.AddButton("恢复默认数值", () => { Settings.I = new Settings(); Settings.Save(); Debug.Log("[RoadRepair] 已恢复默认值，重开设置页可看到新数值"); });
            o.AddButton("把当前修路任务写进日志", () => Debug.Log(Jobs.Report() + "；" + Stuck.Report()));
        }
    }

    public class Settings
    {
        public bool Enabled = true, UseVehicle = true, ChargeCost = true, Fallback = true, Pedestrian = true;
        public float DelayFrames = 600f, WorkFrames = 900f, MaxDistance = 2000f, MaxJobs = 8f, CostPct = 100f, FallbackFrames = 6000f;
        // 0.2.0 铁路 + 直升机
        public bool Rail = true, RailHeli = true;
        public float HeliCruise = 60f, HeliHover = 12f, HeliSpeed = 30f, HeliMaxDistance = 6000f;
        // 0.3.0 卡住的救援直升机/救援车（用户 2026-12-27：活干完回到自己停机坪上空，三架在那上下晃不落地；「它没有在 working，你就不应该让它继续 working」）
        public bool StuckFix = true, StuckCars = false, StuckOtherCopters = false;
        public float StuckSeconds = 60f, StuckMoveM = 8f;
        public int SettingsVersion = 1;
        public static Settings I = new Settings();
        static string FilePath => Path.Combine(DataLocation.localApplicationData, "RoadRepair.xml");
        public static void Load()
        {
            try { if (File.Exists(FilePath)) using (var r = new StreamReader(FilePath)) I = (Settings)new XmlSerializer(typeof(Settings)).Deserialize(r); }
            catch (Exception e) { Debug.LogWarning("[RoadRepair] 读设置失败，用默认值: " + e.Message); I = new Settings(); }
        }
        public static void Save()
        {
            try { using (var w = new StreamWriter(FilePath)) new XmlSerializer(typeof(Settings)).Serialize(w, I); }
            catch (Exception e) { Debug.LogWarning("[RoadRepair] 存设置失败: " + e.Message); }
        }
    }

    static class Patcher
    {
        const string Id = "kiro.roadrepair"; static bool done;
        public static void Apply()
        {
            if (done) return;
            try
            {
                var h = new Harmony(Id);
                var m = typeof(DisasterResponseVehicleAI).GetMethod("SimulationStep", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                    new[] { typeof(ushort), typeof(Vehicle).MakeByRefType(), typeof(Vehicle.Frame).MakeByRefType(), typeof(ushort), typeof(Vehicle).MakeByRefType(), typeof(int) }, null);
                if (m == null) throw new Exception("找不到 DisasterResponseVehicleAI.SimulationStep(6 参数)");
                h.Patch(m, new HarmonyMethod(typeof(Patcher).GetMethod(nameof(HoldPrefix), BindingFlags.Static | BindingFlags.NonPublic)) { priority = Priority.First });
                int n = 1;
                // 0.2.0：救援直升机修铁路 —— DisasterResponseCopterAI 自己声明的 6 参数逐帧（_ALL.cs 434386 类内）
                var mh = typeof(DisasterResponseCopterAI).GetMethod("SimulationStep", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null,
                    new[] { typeof(ushort), typeof(Vehicle).MakeByRefType(), typeof(Vehicle.Frame).MakeByRefType(), typeof(ushort), typeof(Vehicle).MakeByRefType(), typeof(int) }, null);
                if (mh != null) { h.Patch(mh, new HarmonyMethod(typeof(Patcher).GetMethod(nameof(HeliPrefix), BindingFlags.Static | BindingFlags.NonPublic)) { priority = Priority.First }); n++; HeliPatched = true; }
                else Debug.LogWarning("[RoadRepair] 找不到 DisasterResponseCopterAI.SimulationStep(6 参数)，铁路改为超时直接修");
                done = true;
                Debug.Log($"[RoadRepair] Patching result: Success，补丁 {n} 个");
            }
            catch (Exception e) { Debug.LogError("[RoadRepair] Patching result: Failed：" + e); }
        }
        public static void Remove() { if (done) { new Harmony(Id).UnpatchAll(Id); done = false; HeliPatched = false; } }
        public static bool HeliPatched;

        // 0.2.0 修铁路的救援直升机：整段接管飞行（升高 → 直飞 → 降到悬停高度 → 悬停），跳过原版逐帧
        static int heliErr;
        static bool HeliPrefix(ushort vehicleID, ref Vehicle vehicleData, ref Vehicle.Frame frameData)
        {
            HeliCtl c = Jobs.Heli(vehicleID); if (c == null) return true;
            try
            {
                var s = Settings.I; var tm = Singleton<TerrainManager>.instance;
                uint now = Singleton<SimulationManager>.instance.m_currentFrameIndex;
                float dt = c.Last == 0 ? 16f / 60f : Mathf.Clamp((now - c.Last) / 60f, 1f / 60f, 1f); c.Last = now;
                Vector3 p = frameData.m_position, t = c.Target;
                Vector2 dh = new Vector2(t.x - p.x, t.z - p.z); float horiz = dh.magnitude;
                float ground = Mathf.Max(tm.SampleRawHeightSmoothWithWater(p, false, 0f), tm.SampleRawHeightSmoothWithWater(t, false, 0f));
                float hover = t.y + Mathf.Clamp(s.HeliHover, 2f, 100f);
                float cruise = Mathf.Max(ground, t.y) + Mathf.Clamp(s.HeliCruise, 10f, 300f);
                float wantY = horiz > 60f ? cruise : hover;
                float spd = Mathf.Clamp(s.HeliSpeed, 2f, 120f), vsp = 8f;
                // 还低于地面 + 15 米时先只爬升（出库别横着撞楼）
                bool climbFirst = horiz > 60f && p.y < Mathf.Max(tm.SampleRawHeightSmoothWithWater(p, false, 0f), t.y) + 15f;
                Vector3 step = Vector3.zero;
                if (!climbFirst && horiz > 0.05f)
                {
                    float hs = Mathf.Min(horiz, spd * dt * Mathf.Clamp01(horiz / 40f + 0.25f));   // 快到时减速
                    step.x = dh.x / horiz * hs; step.z = dh.y / horiz * hs;
                }
                step.y = Mathf.Clamp(wantY - p.y, -vsp * dt, vsp * dt);
                Vector3 np = p + step;
                if (new Vector2(step.x, step.z).sqrMagnitude > 0.0004f)
                    frameData.m_rotation = Quaternion.RotateTowards(frameData.m_rotation, Quaternion.LookRotation(new Vector3(step.x, 0f, step.z)), 90f * dt);
                frameData.m_velocity = step * (16f / Mathf.Max(1e-3f, dt * 60f));   // 每模拟步（16 帧）的位移，给渲染插值
                frameData.m_position = np;
                frameData.m_swayVelocity = new Vector3(0f, 10f, 0f); frameData.m_swayPosition = Vector3.zero;   // 旋翼保持转动
                frameData.m_steerAngle = 0f; frameData.m_angleVelocity = 0f;
                bool blink = ((now + vehicleID) & 0x10) != 0;
                frameData.m_lightIntensity = new Vector4(5f, 5f, blink ? 5f : 0f, blink ? 0f : 5f);
                frameData.m_underground = false; frameData.m_transition = false;
                vehicleData.m_flags = (vehicleData.m_flags | Vehicle.Flags.Flying | Vehicle.Flags.Emergency2) & ~(Vehicle.Flags.Landing | Vehicle.Flags.TakingOff | Vehicle.Flags.Stopped);
                vehicleData.m_blockCounter = 0;
                c.Pos = np; c.Horiz = new Vector2(t.x - np.x, t.z - np.z).magnitude; c.Hovering = c.Horiz < 15f && Mathf.Abs(np.y - hover) < 3f;
                return false;
            }
            catch (Exception e) { if (heliErr++ < 5) Debug.LogWarning("[RoadRepair] 直升机接管出错，交还原版: " + e.Message); return true; }
        }

        // 施工中的车：原地停住（速度清零、跳过原版逐帧模拟），开警灯
        static bool HoldPrefix(ushort vehicleID, ref Vehicle vehicleData, ref Vehicle.Frame frameData)
        {
            if (!Jobs.IsHeld(vehicleID)) return true;
            frameData.m_velocity = Vector3.zero;
            vehicleData.m_flags |= Vehicle.Flags.Emergency2 | Vehicle.Flags.Stopped;
            return false;
        }
    }

    public class Loading : LoadingExtensionBase
    {
        public override void OnLevelLoaded(LoadMode mode) { Jobs.Reset(); Stuck.Reset(); Jobs.Loaded = true; Exp.Start(); }
        public override void OnLevelUnloading() { Jobs.Loaded = false; Jobs.Reset(); Stuck.Reset(); }
    }

    public class Threading : ThreadingExtensionBase
    {
        public override void OnAfterSimulationFrame() { try { Jobs.Tick(); } catch (Exception e) { Jobs.Error(e); } try { Stuck.Tick(); } catch (Exception e) { Stuck.Error(e); } }
        public override void OnUpdate(float realTimeDelta, float simulationTimeDelta) { try { Exp.Update(); } catch (Exception e) { Debug.LogWarning("[RoadRepair] 实验: " + e.Message); } }
    }

    // ===== 0.3.0 卡住的灾难救援直升机 / 救援车：没在干活就别占着编制 =====
    // 用户 2026-12-27：「那个直升机是已经干完活了，正在回程，已经回到自己老家了，在自己老家的停机坪上面，三个飞机在那上下晃，活已经干完了」
    //                 「本质上，那个东西应该已经不可用了；它没有在 working，你就不应该让它继续 working」
    // 机制（反编译核过 `_ALL.cs`）：直升机要**同时**满足「水平停住 + 不在起飞/飞行/降落 + 旋翼转速 m_swayVelocity.y < 0.1」
    //   才会走 ArriveAtDestination 退场（HelicopterAI 6 参数逐帧 440230 起那段 else if），灾难救援机退场后由基地按配额补新机；
    //   任一条件长期不满足（落不下去、旋翼不停、或反复起降）就会一直悬在停机坪上空 —— 玩家只能手动删车（用户就是这么解决的）。
    // 看门狗做的事：每 64 帧扫一遍这些车，盯「水平位置 + 任务标志位 + 目标楼 + 目标楼的救援进度」四样。
    //   注意**不看**起飞/降落/飞行这几个标志和垂直位置——上下晃本身就是症状，看了反而每次都把计时清零。
    //   超过「判定秒数」四样都没变 → 第一步解除目标（SetTarget 0：让原版自己回基地或重新派单），再卡住 → 直接回收（ReleaseVehicle，和玩家手动删车等效）。
    public static class Stuck
    {
        const Vehicle.Flags Mission = Vehicle.Flags.Emergency1 | Vehicle.Flags.Emergency2 | Vehicle.Flags.GoingBack | Vehicle.Flags.WaitingTarget;
        class St { public uint Frame; public Vector3 Pos; public Vehicle.Flags Flags; public ushort Target; public byte Prog; public bool Acted; }
        static readonly Dictionary<ushort, St> seen = new Dictionary<ushort, St>();
        public static int Watched, Cleared, Released, Errors;
        static int errLogged;
        public static void Reset() { seen.Clear(); Watched = Cleared = Released = Errors = 0; errLogged = 0; }
        public static void Error(Exception e) { Errors++; if (errLogged++ < 5) Debug.LogWarning("[RoadRepair] 卡住看门狗出错: " + e); }
        public static string Report() => $"卡住看门狗：在盯 {Watched} 辆，解除目标 {Cleared} 次，回收 {Released} 辆，异常 {Errors}";

        // 玩家正在开/接管的那辆车（驾驶任务 DriveMission 的 Takeover.FrozenId），反射读，没装就是 0
        static bool triedBridge; static FieldInfo frozenField;
        static ushort PlayerVehicle()
        {
            if (!triedBridge)
            {
                triedBridge = true;
                try
                {
                    foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        Type t = null; try { t = a.GetType("DriveMission.Takeover", false); } catch { }
                        if (t == null) continue;
                        var f = t.GetField("FrozenId", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                        if (f != null && f.FieldType == typeof(ushort)) { frozenField = f; break; }
                    }
                }
                catch { }
            }
            try { return frozenField != null ? (ushort)frozenField.GetValue(null) : (ushort)0; } catch { return 0; }
        }

        public static void Tick()
        {
            var s = Settings.I;
            if (!Jobs.Loaded || !s.StuckFix) { if (seen.Count > 0) seen.Clear(); return; }
            uint frame = Singleton<SimulationManager>.instance.m_currentFrameIndex;
            if ((frame & 63) != 0) return;
            uint limit = (uint)Mathf.Max(600f, s.StuckSeconds * 60f);          // 判定秒数按 1 倍速的模拟帧算（60 帧/秒），下限 10 秒
            float moveSq = Mathf.Max(1f, s.StuckMoveM) * Mathf.Max(1f, s.StuckMoveM);
            var vm = Singleton<VehicleManager>.instance; var vs = vm.m_vehicles.m_buffer;
            var bs = Singleton<BuildingManager>.instance.m_buildings.m_buffer;
            ushort player = PlayerVehicle();
            int n = 0;
            for (int i = 1; i < vm.m_vehicles.m_size; i++)
            {
                ushort v = (ushort)i;
                if ((vs[v].m_flags & (Vehicle.Flags.Created | Vehicle.Flags.Deleted)) != Vehicle.Flags.Created) { if (seen.Count > 0) seen.Remove(v); continue; }
                var info = vs[v].Info; if (info == null || info.m_vehicleAI == null) continue;
                var ai = info.m_vehicleAI;
                bool heli = ai is DisasterResponseCopterAI;
                bool car = ai is DisasterResponseVehicleAI;
                bool other = s.StuckOtherCopters && !heli && info.m_vehicleType == VehicleInfo.VehicleType.Helicopter
                             && (ai is AmbulanceCopterAI || ai is FireCopterAI || ai is PoliceCopterAI);
                if (!(heli || other || (car && s.StuckCars))) continue;
                if (v == player || Jobs.Heli(v) != null || Jobs.IsHeld(v)) { seen.Remove(v); continue; }   // 玩家在开的、本模组自己在控的不算
                n++;
                Vector3 pos = vs[v].GetLastFramePosition();
                var fl = vs[v].m_flags & Mission;
                ushort tb = vs[v].m_targetBuilding;
                byte prog = tb != 0 ? bs[tb].m_levelUpProgress : (byte)0;
                St st;
                if (!seen.TryGetValue(v, out st)) { seen[v] = new St { Frame = frame, Pos = pos, Flags = fl, Target = tb, Prog = prog }; continue; }
                bool moved = (new Vector2(pos.x - st.Pos.x, pos.z - st.Pos.z)).sqrMagnitude > moveSq;   // 只看水平位移：上下晃不算「在干活」
                if (moved || fl != st.Flags || tb != st.Target || prog != st.Prog)
                { st.Frame = frame; st.Pos = pos; st.Flags = fl; st.Target = tb; st.Prog = prog; st.Acted = false; continue; }
                if (frame - st.Frame < limit) continue;
                string what = heli ? "救援直升机" : car ? "救援车" : "服务直升机";
                string where = tb != 0 ? $"目标楼 {tb}" : (fl & Vehicle.Flags.GoingBack) != 0 ? "回程中" : (fl & Vehicle.Flags.WaitingTarget) != 0 ? "等任务" : "无目标";
                // 0.3.1：动手之前先把现场写清楚，下次再出现就能从日志判断卡在原版哪一支
                //   （旋翼只在「不在起飞/降落/飞行」那支里每步 −0.5，要降到 0.1 以下才退场；Landing 在 targetPos.w != 0 时永远清不掉；
                //     离目标点超过 1 米又会立刻重置 TakingOff —— 这三条正是「上下晃不落地」的成因）
                string diag;
                try
                {
                    var fr = vs[v].GetLastFrameData();
                    ushort src = vs[v].m_sourceBuilding;
                    float dSrc = src != 0 ? Vector3.Distance(pos, bs[src].m_position) : -1f;
                    diag = $"旋翼 {fr.m_swayVelocity.y:0.##}，标志 0x{(uint)vs[v].m_flags:X}（"
                         + ((vs[v].m_flags & Vehicle.Flags.TakingOff) != 0 ? "起飞 " : "")
                         + ((vs[v].m_flags & Vehicle.Flags.Flying) != 0 ? "飞行 " : "")
                         + ((vs[v].m_flags & Vehicle.Flags.Landing) != 0 ? "降落 " : "")
                         + ((vs[v].m_flags & Vehicle.Flags.Stopped) != 0 ? "停住 " : "")
                         + ((vs[v].m_flags & Vehicle.Flags.WaitingTarget) != 0 ? "等任务 " : "")
                         + ((vs[v].m_flags & Vehicle.Flags.GoingBack) != 0 ? "回程 " : "")
                         + ((vs[v].m_flags & Vehicle.Flags.Emergency2) != 0 ? "响应 " : "")
                         + $"），等待计数 {vs[v].m_waitCounter}，堵塞计数 {vs[v].m_blockCounter}，"
                         + $"目标点高度 w=[{vs[v].m_targetPos0.w:0.#},{vs[v].m_targetPos1.w:0.#},{vs[v].m_targetPos2.w:0.#},{vs[v].m_targetPos3.w:0.#}]，"
                         + $"离基地 {(dSrc < 0f ? "无基地" : dSrc.ToString("0") + " 米")}"
                         + (tb != 0 ? $"，目标楼救援进度 {prog}/255、楼标志 0x{(uint)bs[tb].m_flags:X}" : "");
                }
                catch { diag = "现场信息读取失败"; }
                if (!st.Acted && tb != 0)
                {
                    uint stuckFor = (frame - st.Frame) / 60;
                    ai.SetTarget(v, ref vs[v], 0);
                    st.Acted = true; st.Frame = frame; st.Pos = pos; Cleared++;
                    Debug.Log($"[RoadRepair] {what} #{v} 在 {where} 卡了约 {stuckFor} 秒没进展（门槛 {s.StuckSeconds:0} 秒），先解除它的目标，交还原版自己回基地或重新派单。现场：" + diag);
                }
                else
                {
                    seen.Remove(v); Released++;
                    Debug.Log($"[RoadRepair] {what} #{v}（{where}）卡住超过 {s.StuckSeconds:0} 秒、位置和进度都没变 → 回收，基地会按配额补一辆新的。现场：" + diag);
                    vm.ReleaseVehicle(v);
                }
            }
            Watched = n;
        }
    }

    public class Job
    {
        public ushort Seg, Depot, Vehicle, TargetB; public uint Seen, DispatchedAt, WorkAt; public int State, Tries; // 0 等派车 1 在路上 2 施工中
        public bool Rail, Heli;   // 0.2.0：铁路 / 这次派的是直升机
    }

    // 0.2.0 被接管的救援直升机（模拟线程读写）
    public class HeliCtl { public Vector3 Target, Pos; public uint Last; public float Horiz = 1e9f; public bool Hovering; }

    public static class Jobs
    {
        public static bool Loaded;
        static readonly Dictionary<ushort, Job> jobs = new Dictionary<ushort, Job>();
        static readonly HashSet<ushort> held = new HashSet<ushort>();
        static readonly Dictionary<ushort, HeliCtl> helis = new Dictionary<ushort, HeliCtl>();
        public static int RailRepaired, HeliDispatched;
        public static HeliCtl Heli(ushort v) { lock (helis) { if (helis.Count == 0) return null; HeliCtl c; return helis.TryGetValue(v, out c) ? c : null; } }
        public static int Repaired, ByVehicle, ByFallback, Dispatched, Lost, NoMoney, Errors; public static long Spent;
        static Randomizer rnd = new Randomizer(20261220);
        static MethodInfo sp7;

        public static void Reset() { lock (held) held.Clear(); lock (helis) helis.Clear(); lock (jobs) jobs.Clear(); Repaired = ByVehicle = ByFallback = Dispatched = Lost = NoMoney = RailRepaired = HeliDispatched = 0; Spent = 0; }
        public static bool IsHeld(ushort v) { lock (held) return held.Count > 0 && held.Contains(v); }
        public static void Error(Exception e) { if (Errors++ < 20) Debug.LogError("[RoadRepair] 出错：" + e); }
        static void Log(string s) { Debug.Log("[RoadRepair] " + s); }

        static bool IsRoad(NetInfo info)
        {
            if (info == null || info.m_netAI == null) return false;
            var ai = info.m_netAI;
            if (ai is RoadBaseAI) return true;
            return Settings.I.Pedestrian && (ai is PedestrianPathAI || ai is PedestrianBridgeAI || ai is PedestrianWayAI);
        }
        // 0.2.0：火车轨道（含单轨 MonorailTrackAI : TrainTrackBaseAI）、地铁轨道（只有地面/高架的会被灾难弄坏）
        static bool IsRail(NetInfo info)
        {
            if (!Settings.I.Rail || info == null || info.m_netAI == null) return false;
            return info.m_netAI is TrainTrackBaseAI || info.m_netAI is MetroTrackBaseAI;
        }

        public static void Tick()
        {
            if (!Loaded || !Settings.I.Enabled) return;
            uint frame = Singleton<SimulationManager>.instance.m_currentFrameIndex;
            if ((frame & 255) == 0) Scan(frame);
            if ((frame & 15) != 0) return;
            var s = Settings.I;
            List<Job> list; lock (jobs) list = new List<Job>(jobs.Values);
            int busy = 0; foreach (var j in list) if (j.State > 0) busy++;
            var vs = Singleton<VehicleManager>.instance.m_vehicles.m_buffer;
            var segs = Singleton<NetManager>.instance.m_segments.m_buffer;
            foreach (var j in list)
            {
                if ((segs[j.Seg].m_flags & (NetSegment.Flags.Created | NetSegment.Flags.Deleted | NetSegment.Flags.Collapsed)) != (NetSegment.Flags.Created | NetSegment.Flags.Collapsed))
                {   // 玩家自己修了 / 拆了
                    Finish(j, false); continue;
                }
                switch (j.State)
                {
                    case 0:
                        if (frame - j.Seen < (uint)s.DelayFrames) break;
                        if ((j.Rail ? s.RailHeli && Patcher.HeliPatched : s.UseVehicle) && busy < (int)s.MaxJobs && j.Tries < 3 && Dispatch(j, frame)) { busy++; break; }
                        if (s.Fallback && (j.Tries >= 3 || frame - j.Seen >= (uint)s.FallbackFrames)) { if (Repair(j.Seg, j.Tries >= 3 ? "救援车到不了，直接修" : "附近没有可派的救援车，超时直接修")) { ByFallback++; Finish(j, false); } }
                        break;
                    case 1:
                        {
                            ushort v = j.Vehicle;
                            bool alive = v != 0 && (vs[v].m_flags & (Vehicle.Flags.Created | Vehicle.Flags.Deleted)) == Vehicle.Flags.Created && vs[v].m_sourceBuilding == j.Depot && vs[v].Info != null
                                && (j.Heli ? vs[v].Info.m_vehicleAI is DisasterResponseCopterAI : vs[v].Info.m_vehicleAI is DisasterResponseVehicleAI);
                            if (!alive)
                            {   // 0.1.1：原来每次都把计时清零、不计失败次数 → 每 16 帧派一辆新车，实测 1 局派了几百辆（12-20 日志）
                                Lost++; j.Tries++; j.State = 0; lock (helis) helis.Remove(v); j.Vehicle = 0;
                                if (j.Tries <= 3 || Lost % 20 == 1) Log($"派去修「{SegName(j.Seg)}」的车不见了（寻路失败或被收回），第 {j.Tries} 次");
                                if (j.Tries >= 3 && s.Fallback) { if (Repair(j.Seg, "救援车 3 次都到不了，直接修")) { ByFallback++; Finish(j, false); } }
                                break;
                            }
                            Vector3 p = vs[v].GetLastFramePosition();
                            HeliCtl hc = j.Heli ? Heli(v) : null;
                            if (j.Heli ? hc != null && hc.Hovering : DistToSeg(j.Seg, p) < 60f)
                            {
                                j.State = 2; j.WorkAt = frame; lock (held) held.Add(v);
                                Log($"救援{(j.Heli ? "直升机" : "车")} #{v} 到达「{SegName(j.Seg)}」{(j.Heli ? "上空悬停" : "")}，开始抢修（{s.WorkFrames:0} 帧）");
                            }
                            else if (frame - j.DispatchedAt > 12000) { Log($"救援车 #{v} 去「{SegName(j.Seg)}」超时，放弃这辆车"); Release(j); j.State = 0; j.Vehicle = 0; j.Tries++; }
                            break;
                        }
                    case 2:
                        if (frame - j.WorkAt < (uint)s.WorkFrames) break;
                        if (Repair(j.Seg, $"救援{(j.Heli ? "直升机" : "车")} #{j.Vehicle} 抢修完成")) { ByVehicle++; Finish(j, true); }
                        else { j.WorkAt = frame; }   // 钱不够：车继续等
                        break;
                }
            }
        }

        static void Scan(uint frame)
        {
            var nm = Singleton<NetManager>.instance; var segs = nm.m_segments.m_buffer; int added = 0;
            for (ushort i = 1; i < segs.Length; i++)
            {
                if ((segs[i].m_flags & (NetSegment.Flags.Created | NetSegment.Flags.Deleted | NetSegment.Flags.Collapsed)) != (NetSegment.Flags.Created | NetSegment.Flags.Collapsed)) continue;
                bool rail = IsRail(segs[i].Info);
                if (!rail && !IsRoad(segs[i].Info)) continue;
                lock (jobs) { if (jobs.ContainsKey(i)) continue; jobs[i] = new Job { Seg = i, Seen = frame, Rail = rail }; }
                added++;
            }
            if (added > 0) Log($"发现 {added} 段被灾难损坏的路/铁路，排队等救援（全城待修 {jobs.Count}）");
        }

        static void Finish(Job j, bool sendHome)
        {
            if (sendHome || j.Vehicle != 0) Release(j);
            lock (jobs) jobs.Remove(j.Seg);
        }

        static void Release(Job j)
        {
            ushort v = j.Vehicle; lock (held) held.Remove(v); lock (helis) helis.Remove(v);
            if (v == 0) return;
            var vs = Singleton<VehicleManager>.instance.m_vehicles.m_buffer;
            if ((vs[v].m_flags & Vehicle.Flags.Created) == 0 || vs[v].Info == null) return;
            vs[v].m_flags &= ~(Vehicle.Flags.Stopped | Vehicle.Flags.Emergency2);
            try { vs[v].Info.m_vehicleAI.SetTarget(v, ref vs[v], 0); } catch (Exception e) { Error(e); }   // 目标清零 = 原版回站
        }

        // ---- 派车 ----
        static bool Dispatch(Job j, uint frame)
        {
            if (j.Rail) return DispatchHeli(j, frame);
            var s = Settings.I;
            var bm = Singleton<BuildingManager>.instance; var bs = bm.m_buildings.m_buffer; var vs = Singleton<VehicleManager>.instance.m_vehicles.m_buffer;
            Vector3 mid = Singleton<NetManager>.instance.m_segments.m_buffer[j.Seg].m_middlePosition;
            ushort best = 0; float bd = s.MaxDistance * s.MaxDistance;
            for (ushort b = 1; b < bs.Length; b++)
            {
                if ((bs[b].m_flags & (Building.Flags.Created | Building.Flags.Completed | Building.Flags.Deleted | Building.Flags.Collapsed)) != (Building.Flags.Created | Building.Flags.Completed)) continue;
                var info = bs[b].Info; var ai = info != null ? info.m_buildingAI as DisasterResponseBuildingAI : null; if (ai == null) continue;
                if (bs[b].m_productionRate == 0) continue;
                float d = (bs[b].m_position - mid).sqrMagnitude; if (d >= bd) continue;
                int own = 0; ushort ov = bs[b].m_ownVehicles; int g = 0;
                while (ov != 0 && g++ < 16384) { if (vs[ov].Info != null && vs[ov].Info.m_vehicleType == VehicleInfo.VehicleType.Car) own++; ov = vs[ov].m_nextOwnVehicle; }
                if (own >= Mathf.Max(1, ai.m_vehicleCount)) continue;
                best = b; bd = d;
            }
            if (best == 0) return false;
            var binfo = bs[best].Info;
            var vinfo = Singleton<VehicleManager>.instance.GetRandomVehicleInfo(ref rnd, binfo.m_class.m_service, binfo.m_class.m_subService, binfo.m_class.m_level, VehicleInfo.VehicleType.Car);
            if (vinfo == null || !(vinfo.m_vehicleAI is DisasterResponseVehicleAI)) { Log($"「{bm.GetBuildingName(best, InstanceID.Empty)}」找不到可用的救援车型"); return false; }
            j.Heli = false;
            ushort v;
            if (!Singleton<VehicleManager>.instance.CreateVehicle(out v, ref rnd, vinfo, bs[best].m_position, TransferManager.TransferReason.Collapsed, false, true)) return false;
            vinfo.m_vehicleAI.SetSource(v, ref vs[v], best);
            ushort tb = NearestBuilding(mid, 90f, best);
            if (tb != 0) vinfo.m_vehicleAI.SetTarget(v, ref vs[v], tb);
            else
            {   // 坏路旁边没有楼：直接寻路到路段中点（受保护的 StartPathFind 7 参数版，反射核过）
                try
                {
                    if (sp7 == null) foreach (var m in typeof(DisasterResponseVehicleAI).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)) if (m.Name == "StartPathFind" && m.GetParameters().Length == 7) sp7 = m;
                    var args = new object[] { v, vs[v], vs[v].GetLastFramePosition(), mid, true, true, false };
                    bool ok = (bool)sp7.Invoke(vinfo.m_vehicleAI, args);
                    vs[v] = (Vehicle)args[1];
                    if (!ok) { Singleton<VehicleManager>.instance.ReleaseVehicle(v); Log($"去「{SegName(j.Seg)}」寻路失败"); j.Tries++; return false; }
                }
                catch (Exception e) { Error(e); Singleton<VehicleManager>.instance.ReleaseVehicle(v); j.Tries++; return false; }
            }
            vs[v].m_flags |= Vehicle.Flags.Emergency2;
            j.State = 1; j.Depot = best; j.Vehicle = v; j.TargetB = tb; j.DispatchedAt = frame; Dispatched++;
            Log($"「{bm.GetBuildingName(best, InstanceID.Empty)}」派出救援车 #{v} 去修「{SegName(j.Seg)}」（{Mathf.Sqrt(bd):0} 米{(tb != 0 ? "，导航到旁边的楼 " + tb : "，直接导航到路段")}）");
            return true;
        }

        // 0.2.0 铁路：从灾难救援单位 / 灾难直升机场派一架救援直升机
        static bool DispatchHeli(Job j, uint frame)
        {
            var s = Settings.I;
            var bm = Singleton<BuildingManager>.instance; var bs = bm.m_buildings.m_buffer; var vs = Singleton<VehicleManager>.instance.m_vehicles.m_buffer;
            Vector3 mid = Singleton<NetManager>.instance.m_segments.m_buffer[j.Seg].m_middlePosition;
            ushort best = 0; float bd = s.HeliMaxDistance * s.HeliMaxDistance;
            for (ushort b = 1; b < bs.Length; b++)
            {
                if ((bs[b].m_flags & (Building.Flags.Created | Building.Flags.Completed | Building.Flags.Deleted | Building.Flags.Collapsed)) != (Building.Flags.Created | Building.Flags.Completed)) continue;
                var info = bs[b].Info; if (info == null || info.m_class == null) continue;
                int cap;
                if (info.m_buildingAI is DisasterResponseBuildingAI) cap = ((DisasterResponseBuildingAI)info.m_buildingAI).m_helicopterCount;
                else if (info.m_buildingAI is HelicopterDepotAI && info.m_class.m_service == ItemClass.Service.Disaster) cap = ((HelicopterDepotAI)info.m_buildingAI).m_helicopterCount;
                else continue;
                if (cap <= 0 || bs[b].m_productionRate == 0) continue;
                float d = (bs[b].m_position - mid).sqrMagnitude; if (d >= bd) continue;
                int own = 0; ushort ov = bs[b].m_ownVehicles; int g = 0;
                while (ov != 0 && g++ < 16384) { if (vs[ov].Info != null && vs[ov].Info.m_vehicleType == VehicleInfo.VehicleType.Helicopter) own++; ov = vs[ov].m_nextOwnVehicle; }
                if (own >= cap) continue;
                best = b; bd = d;
            }
            if (best == 0) return false;
            var binfo = bs[best].Info;
            var vinfo = Singleton<VehicleManager>.instance.GetRandomVehicleInfo(ref rnd, binfo.m_class.m_service, binfo.m_class.m_subService, binfo.m_class.m_level, VehicleInfo.VehicleType.Helicopter);
            if (vinfo == null || !(vinfo.m_vehicleAI is DisasterResponseCopterAI)) { Log($"「{bm.GetBuildingName(best, InstanceID.Empty)}」找不到可用的救援直升机型"); return false; }
            ushort tb = NearestBuilding(mid, 400f, best);
            if (tb == 0) tb = best;   // 轨道附近没有楼：先以本站为目标起飞，出库后由前缀接管飞过去
            ushort v;
            if (!Singleton<VehicleManager>.instance.CreateVehicle(out v, ref rnd, vinfo, bs[best].m_position, TransferManager.TransferReason.Collapsed2, false, true)) return false;
            vinfo.m_vehicleAI.SetSource(v, ref vs[v], best);
            lock (helis) helis[v] = new HeliCtl { Target = mid };   // 先登记：起飞后第一步就由前缀接管（跳过原版「目标楼没塌就回站」）
            vinfo.m_vehicleAI.SetTarget(v, ref vs[v], tb);
            if ((vs[v].m_flags & Vehicle.Flags.Created) == 0) { lock (helis) helis.Remove(v); Log($"派直升机去「{SegName(j.Seg)}」寻路失败"); j.Tries++; return false; }
            vs[v].m_flags |= Vehicle.Flags.Emergency2;
            j.State = 1; j.Depot = best; j.Vehicle = v; j.TargetB = tb; j.DispatchedAt = frame; j.Heli = true; Dispatched++; HeliDispatched++;
            Log($"「{bm.GetBuildingName(best, InstanceID.Empty)}」派出救援直升机 #{v} 去修铁路「{SegName(j.Seg)}」（{Mathf.Sqrt(bd):0} 米）");
            return true;
        }

        static ushort NearestBuilding(Vector3 p, float r, ushort except)
        {
            var bs = Singleton<BuildingManager>.instance.m_buildings.m_buffer; ushort best = 0; float bd = r * r;
            for (ushort b = 1; b < bs.Length; b++)
            {
                if (b == except || (bs[b].m_flags & (Building.Flags.Created | Building.Flags.Deleted)) != Building.Flags.Created || bs[b].m_parentBuilding != 0) continue;
                float d = (bs[b].m_position - p).sqrMagnitude; if (d < bd) { bd = d; best = b; }
            }
            return best;
        }

        static float DistToSeg(ushort seg, Vector3 p)
        {
            var nm = Singleton<NetManager>.instance; var sg = nm.m_segments.m_buffer[seg]; var nodes = nm.m_nodes.m_buffer;
            Vector3 a = nodes[sg.m_startNode].m_position, b = nodes[sg.m_endNode].m_position;
            Vector2 ab = new Vector2(b.x - a.x, b.z - a.z), ap = new Vector2(p.x - a.x, p.z - a.z);
            float t = ab.sqrMagnitude > 0.01f ? Mathf.Clamp01(Vector2.Dot(ap, ab) / ab.sqrMagnitude) : 0f;
            float dm = new Vector2(p.x - sg.m_middlePosition.x, p.z - sg.m_middlePosition.z).magnitude;
            return Mathf.Min(dm, (ap - ab * t).magnitude);
        }

        public static string SegName(ushort seg)
        {
            try { string n = Singleton<NetManager>.instance.GetSegmentName(seg); if (!string.IsNullOrEmpty(n)) return n; } catch { }
            var info = Singleton<NetManager>.instance.m_segments.m_buffer[seg].Info;
            return (info != null ? info.GetUncheckedLocalizedTitle() : "路段") + " #" + seg;
        }

        // ---- 修路：CollapseSegment 的逆操作 ----
        public static bool Repair(ushort seg, string why)
        {
            var s = Settings.I; var nm = Singleton<NetManager>.instance; var segs = nm.m_segments.m_buffer; var nodes = nm.m_nodes.m_buffer;
            var info = segs[seg].Info; if (info == null) return false;
            int cost = 0;
            if (s.ChargeCost)
            {
                Vector3 a = nodes[segs[seg].m_startNode].m_position, b = nodes[segs[seg].m_endNode].m_position;
                try { cost = Mathf.RoundToInt(info.m_netAI.GetConstructionCost(a, b, nodes[segs[seg].m_startNode].m_elevation, nodes[segs[seg].m_endNode].m_elevation) * s.CostPct / 100f); } catch { cost = 0; }
                if (cost > 0)
                {
                    var em = Singleton<EconomyManager>.instance;
                    if (em.PeekResource(EconomyManager.Resource.Construction, cost) != cost) { if (NoMoney++ % 20 == 0) Log($"钱不够修「{SegName(seg)}」（要 {cost / 100f:0} 元），等有钱再修"); return false; }
                    em.FetchResource(EconomyManager.Resource.Construction, cost, info.m_class);
                    Spent += cost;
                }
            }
            var old = segs[seg].m_problems;
            segs[seg].m_flags &= ~NetSegment.Flags.Collapsed;
            var dmg = new Notification.ProblemStruct(Notification.Problem1.StructureDamaged | Notification.Problem1.FatalProblem);
            segs[seg].m_problems = Notification.RemoveProblems(segs[seg].m_problems, dmg);
            if (segs[seg].m_problems != old) nm.UpdateSegmentNotifications(seg, old, segs[seg].m_problems);
            var zm = Singleton<ZoneManager>.instance; var blocks = zm.m_blocks.m_buffer;
            foreach (var blk in new[] { segs[seg].m_blockStartLeft, segs[seg].m_blockStartRight, segs[seg].m_blockEndLeft, segs[seg].m_blockEndRight })
                if (blk != 0 && (blocks[blk].m_flags & ZoneBlock.FLAG_COLLAPSED) != 0) { blocks[blk].m_flags &= ~ZoneBlock.FLAG_COLLAPSED; try { zm.UpdateBlock(blk); } catch { } }
            foreach (var nd in new[] { segs[seg].m_startNode, segs[seg].m_endNode })
                if ((nodes[nd].m_flags & NetNode.Flags.Collapsed) != 0) nodes[nd].m_flags &= ~NetNode.Flags.Collapsed;
            nm.UpdateSegment(seg);
            nm.UpdateNode(segs[seg].m_startNode); nm.UpdateNode(segs[seg].m_endNode);
            nm.UpdateSegmentRenderer(seg, true); nm.UpdateSegmentColors(seg);
            Repaired++; if (info.m_netAI is TrainTrackBaseAI || info.m_netAI is MetroTrackBaseAI) RailRepaired++;
            Log($"{why}：「{SegName(seg)}」已修好{(cost > 0 ? $"，花费 {cost / 100f:0} 元" : "")}（累计修好 {Repaired}）");
            return true;
        }

        public static string Report()
        {
            var sb = new System.Text.StringBuilder($"[RoadRepair] 累计修好 {Repaired}（其中铁路 {RailRepaired}；派车 {ByVehicle} / 超时直接修 {ByFallback}），派车 {Dispatched}，车丢失 {Lost}，钱不够 {NoMoney} 次，花费 {Spent / 100f:0} 元，派直升机 {HeliDispatched}；当前任务：");
            lock (jobs) foreach (var j in jobs.Values) sb.Append($"\n   {SegName(j.Seg)}：{(j.Rail ? "[铁路] " : "")}{(j.State == 0 ? "等派车" : j.State == 1 ? (j.Heli ? "直升机在路上 #" : "车在路上 #") + j.Vehicle : "施工中 #" + j.Vehicle)}，尝试 {j.Tries}");
            return sb.ToString();
        }
    }

    // 自动实验：KiroExperiment.txt 里写 collapse_roads=N，读档后 20 秒弄坏 N 段路（RoadBaseAI.CollapseSegment，和灾难一样），看能不能自动修好
    public static class Exp
    {
        static int toCollapse, toCollapseRail; static float at; static bool armed;
        public static void Start()
        {
            armed = false;
            try
            {
                string dir = DataLocation.localApplicationData, f = Path.Combine(dir, "KiroExperiment.txt");
                if (!File.Exists(f)) return;
                var lines = File.ReadAllLines(f); long exp = 0;
                foreach (var ln in lines) if (ln.StartsWith("expires=")) long.TryParse(ln.Substring(8).Trim(), out exp);
                if (DateTime.UtcNow.Ticks > exp) return;   // 0.1.1：只认实验脚本刚写的文件（带过期时间），不读 .done
                toCollapse = toCollapseRail = 0;
                foreach (var ln in lines) if (ln.StartsWith("collapse_roads=")) int.TryParse(ln.Substring(15).Trim(), out toCollapse);
                foreach (var ln in lines) if (ln.StartsWith("collapse_rails=")) int.TryParse(ln.Substring(15).Trim(), out toCollapseRail);   // 0.2.0
                if (toCollapse > 0 || toCollapseRail > 0) { armed = true; at = Time.realtimeSinceStartup + 20f; Debug.Log($"[RoadRepair] 实验：20 秒后弄坏 {toCollapse} 段路"); }
            }
            catch { }
        }
        public static void Update()
        {
            if (!armed || Time.realtimeSinceStartup < at) return;
            armed = false; int n = toCollapse, nr = toCollapseRail;
            Singleton<SimulationManager>.instance.AddAction(() =>
            {
                var nm = Singleton<NetManager>.instance; var segs = nm.m_segments.m_buffer; var r = new Randomizer(7); int done = 0, guard = 0;
                while (done < n && guard++ < 20000)
                {
                    ushort i = (ushort)(1 + r.Int32((uint)(segs.Length - 1)));
                    if ((segs[i].m_flags & (NetSegment.Flags.Created | NetSegment.Flags.Deleted | NetSegment.Flags.Collapsed | NetSegment.Flags.Untouchable)) != NetSegment.Flags.Created) continue;
                    var info = segs[i].Info; if (info == null || !(info.m_netAI is RoadBaseAI)) continue;
                    if (info.m_netAI.CollapseSegment(i, ref segs[i], null, false)) { done++; Debug.Log($"[RoadRepair] 实验：弄坏了「{Jobs.SegName(i)}」#{i}"); }
                }
                done = 0;
                for (ushort i = 1; i < segs.Length && done < nr; i++)
                {
                    if ((segs[i].m_flags & (NetSegment.Flags.Created | NetSegment.Flags.Deleted | NetSegment.Flags.Collapsed | NetSegment.Flags.Untouchable)) != NetSegment.Flags.Created) continue;
                    var info = segs[i].Info; if (info == null || !(info.m_netAI is TrainTrackBaseAI)) continue;
                    if (info.m_netAI.CollapseSegment(i, ref segs[i], null, false)) { done++; Debug.Log($"[RoadRepair] 实验：弄坏了铁路「{Jobs.SegName(i)}」#{i}"); }
                }
            });
        }
    }
}
