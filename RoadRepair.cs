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
        public string Name => "Road Repair 灾后自动修路 0.1.1";
        public string Description => "灾难弄坏的路，由灾难救援单位派车去修：车开到现场停一会儿，修好后扣修路费、回站。";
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
            var o = helper.AddGroup("其他");
            o.AddButton("恢复默认数值", () => { Settings.I = new Settings(); Settings.Save(); Debug.Log("[RoadRepair] 已恢复默认值，重开设置页可看到新数值"); });
            o.AddButton("把当前修路任务写进日志", () => Debug.Log(Jobs.Report()));
        }
    }

    public class Settings
    {
        public bool Enabled = true, UseVehicle = true, ChargeCost = true, Fallback = true, Pedestrian = true;
        public float DelayFrames = 600f, WorkFrames = 900f, MaxDistance = 2000f, MaxJobs = 8f, CostPct = 100f, FallbackFrames = 6000f;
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
                done = true;
                Debug.Log("[RoadRepair] Patching result: Success，补丁 1 个");
            }
            catch (Exception e) { Debug.LogError("[RoadRepair] Patching result: Failed：" + e); }
        }
        public static void Remove() { if (done) { new Harmony(Id).UnpatchAll(Id); done = false; } }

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
        public override void OnLevelLoaded(LoadMode mode) { Jobs.Reset(); Jobs.Loaded = true; Exp.Start(); }
        public override void OnLevelUnloading() { Jobs.Loaded = false; Jobs.Reset(); }
    }

    public class Threading : ThreadingExtensionBase
    {
        public override void OnAfterSimulationFrame() { try { Jobs.Tick(); } catch (Exception e) { Jobs.Error(e); } }
        public override void OnUpdate(float realTimeDelta, float simulationTimeDelta) { try { Exp.Update(); } catch (Exception e) { Debug.LogWarning("[RoadRepair] 实验: " + e.Message); } }
    }

    public class Job
    {
        public ushort Seg, Depot, Vehicle, TargetB; public uint Seen, DispatchedAt, WorkAt; public int State, Tries; // 0 等派车 1 在路上 2 施工中
    }

    public static class Jobs
    {
        public static bool Loaded;
        static readonly Dictionary<ushort, Job> jobs = new Dictionary<ushort, Job>();
        static readonly HashSet<ushort> held = new HashSet<ushort>();
        public static int Repaired, ByVehicle, ByFallback, Dispatched, Lost, NoMoney, Errors; public static long Spent;
        static Randomizer rnd = new Randomizer(20261220);
        static MethodInfo sp7;

        public static void Reset() { lock (held) held.Clear(); lock (jobs) jobs.Clear(); Repaired = ByVehicle = ByFallback = Dispatched = Lost = NoMoney = 0; Spent = 0; }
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
                        if (s.UseVehicle && busy < (int)s.MaxJobs && j.Tries < 3 && Dispatch(j, frame)) { busy++; break; }
                        if (s.Fallback && (j.Tries >= 3 || frame - j.Seen >= (uint)s.FallbackFrames)) { if (Repair(j.Seg, j.Tries >= 3 ? "救援车到不了，直接修" : "附近没有可派的救援车，超时直接修")) { ByFallback++; Finish(j, false); } }
                        break;
                    case 1:
                        {
                            ushort v = j.Vehicle;
                            bool alive = v != 0 && (vs[v].m_flags & (Vehicle.Flags.Created | Vehicle.Flags.Deleted)) == Vehicle.Flags.Created && vs[v].m_sourceBuilding == j.Depot && vs[v].Info != null && vs[v].Info.m_vehicleAI is DisasterResponseVehicleAI;
                            if (!alive)
                            {   // 0.1.1：原来每次都把计时清零、不计失败次数 → 每 16 帧派一辆新车，实测 1 局派了几百辆（12-20 日志）
                                Lost++; j.Tries++; j.State = 0; j.Vehicle = 0;
                                if (j.Tries <= 3 || Lost % 20 == 1) Log($"派去修「{SegName(j.Seg)}」的车不见了（寻路失败或被收回），第 {j.Tries} 次");
                                if (j.Tries >= 3 && s.Fallback) { if (Repair(j.Seg, "救援车 3 次都到不了，直接修")) { ByFallback++; Finish(j, false); } }
                                break;
                            }
                            Vector3 p = vs[v].GetLastFramePosition();
                            if (DistToSeg(j.Seg, p) < 60f)
                            {
                                j.State = 2; j.WorkAt = frame; lock (held) held.Add(v);
                                Log($"救援车 #{v} 到达「{SegName(j.Seg)}」，开始抢修（{s.WorkFrames:0} 帧）");
                            }
                            else if (frame - j.DispatchedAt > 12000) { Log($"救援车 #{v} 去「{SegName(j.Seg)}」超时，放弃这辆车"); Release(j); j.State = 0; j.Vehicle = 0; j.Tries++; }
                            break;
                        }
                    case 2:
                        if (frame - j.WorkAt < (uint)s.WorkFrames) break;
                        if (Repair(j.Seg, $"救援车 #{j.Vehicle} 抢修完成")) { ByVehicle++; Finish(j, true); }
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
                if (!IsRoad(segs[i].Info)) continue;
                lock (jobs) { if (jobs.ContainsKey(i)) continue; jobs[i] = new Job { Seg = i, Seen = frame }; }
                added++;
            }
            if (added > 0) Log($"发现 {added} 段被灾难损坏的路，排队等救援车（全城待修 {jobs.Count}）");
        }

        static void Finish(Job j, bool sendHome)
        {
            if (sendHome || j.Vehicle != 0) Release(j);
            lock (jobs) jobs.Remove(j.Seg);
        }

        static void Release(Job j)
        {
            ushort v = j.Vehicle; lock (held) held.Remove(v);
            if (v == 0) return;
            var vs = Singleton<VehicleManager>.instance.m_vehicles.m_buffer;
            if ((vs[v].m_flags & Vehicle.Flags.Created) == 0 || vs[v].Info == null) return;
            vs[v].m_flags &= ~(Vehicle.Flags.Stopped | Vehicle.Flags.Emergency2);
            try { vs[v].Info.m_vehicleAI.SetTarget(v, ref vs[v], 0); } catch (Exception e) { Error(e); }   // 目标清零 = 原版回站
        }

        // ---- 派车 ----
        static bool Dispatch(Job j, uint frame)
        {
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
            Repaired++;
            Log($"{why}：「{SegName(seg)}」已修好{(cost > 0 ? $"，花费 {cost / 100f:0} 元" : "")}（累计修好 {Repaired}）");
            return true;
        }

        public static string Report()
        {
            var sb = new System.Text.StringBuilder($"[RoadRepair] 累计修好 {Repaired}（派车 {ByVehicle} / 超时直接修 {ByFallback}），派车 {Dispatched}，车丢失 {Lost}，钱不够 {NoMoney} 次，花费 {Spent / 100f:0} 元；当前任务：");
            lock (jobs) foreach (var j in jobs.Values) sb.Append($"\n   {SegName(j.Seg)}：{(j.State == 0 ? "等派车" : j.State == 1 ? "车在路上 #" + j.Vehicle : "施工中 #" + j.Vehicle)}，尝试 {j.Tries}");
            return sb.ToString();
        }
    }

    // 自动实验：KiroExperiment.txt 里写 collapse_roads=N，读档后 20 秒弄坏 N 段路（RoadBaseAI.CollapseSegment，和灾难一样），看能不能自动修好
    public static class Exp
    {
        static int toCollapse; static float at; static bool armed;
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
                foreach (var ln in lines) if (ln.StartsWith("collapse_roads=")) int.TryParse(ln.Substring(15).Trim(), out toCollapse);
                if (toCollapse > 0) { armed = true; at = Time.realtimeSinceStartup + 20f; Debug.Log($"[RoadRepair] 实验：20 秒后弄坏 {toCollapse} 段路"); }
            }
            catch { }
        }
        public static void Update()
        {
            if (!armed || Time.realtimeSinceStartup < at) return;
            armed = false; int n = toCollapse;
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
            });
        }
    }
}
