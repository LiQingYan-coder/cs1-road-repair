# Road Repair / 灾后自动修路

- [English](#english) — 1. Features · 2. Install · 3. Limits · 4. Next
- [中文](#中文) — 一、功能 · 二、安装 · 三、局限 · 四、下一步

> Cities: Skylines 1.21.2-f5 (offline / non-Steam build). 城市天际线 1.21.2-f5（离线版）. Self-made, personal use. 自制，个人使用。

## English

**Road Repair 0.3.0** — Roads destroyed by disasters are repaired automatically: the nearest disaster response unit sends a vehicle, it stops on site, works for a while, the vanilla road cost is charged, and it returns.

### 1. Features

- Repair = exact reverse of RoadBaseAI.CollapseSegment (flags, problems, zone blocks).
- Vehicle holds on site with lights; work time, range, max jobs, cost % configurable.
- Railways (train, monorail, surface/elevated metro tracks): a disaster response helicopter flies over, hovers above the track while repairing, then returns (0.2.0).
- Fallback: no unit or 3 failed dispatches → repaired directly.
- Stuck-vehicle watchdog (0.3.0): a vanilla disaster response helicopter only despawns when it has stopped, is not taking off / flying / landing and its rotor has spun down (m_swayVelocity.y < 0.1), so one that cannot settle keeps hovering over its own helipad forever and holds a slot in the unit. Every 64 frames the mod watches horizontal position, mission flags, target building and the target's rescue progress; if none of them change for the configured time it first clears the target and then releases the vehicle, so the unit dispatches a fresh one. Ground rescue vehicles and other service helicopters are optional.

### 2. Install

Building on section 1, installing is a file copy. Tested on 1.21.2-f5 only.

1. Copy the release folder `RoadRepair` (dll + CitiesHarmony.API.dll if present) to `%LOCALAPPDATA%\Colossal Order\Cities_Skylines\Addons\Mods\`.
2. Requires the Harmony mod (CitiesHarmony) unless the mod is read-only.
3. Enable it in Content Manager → Mods. All settings are in Options → Mod Settings and apply immediately.

### 3. Limits

- In tests vehicles were often recalled before arriving; the fallback did the repair. Needs more in-game testing.
- The rail helicopter flies straight at cruise height and does not avoid buildings taller than that; not yet tested in game.

### 4. Next

Report issues with the game's `output_log.txt`; the mod logs with its own prefix.

---

## 中文

**灾后自动修路 0.3.0**：灾难弄坏的路自动修：最近的灾难救援单位派车过去，车到现场停下施工一段时间，按原版铺路价扣钱，然后回站。

### 一、功能

- 修法是原版 RoadBaseAI.CollapseSegment 的逆操作（标志、问题图标、分区块）。
- 车到现场停车开灯；施工时长、派车距离、同时几辆、扣钱比例都能设。
- 铁路（火车轨道、单轨、地面/高架地铁）：派灾难救援直升机飞过去，在轨道上方悬停抢修，修好后回站（0.2.0）。
- 兜底：附近没有救援单位或派车失败 3 次，直接修好。
- 卡住的救援直升机自动回收（0.3.0）：原版直升机要「停住 + 不在起飞/飞行/降落 + 旋翼转速 m_swayVelocity.y 降到 0.1 以下」才会退场，落不下去就会一直悬在自己停机坪上空、还占着基地的编制。看门狗每 64 帧盯「水平位置 + 任务标志 + 目标楼 + 目标楼救援进度」，到设定秒数四样都没变就先解除目标、再回收，基地按配额补新机；地面救援车和其他服务直升机可选开。

### 二、安装

承接上一节，安装就是拷文件。只在 1.21.2-f5 上测过。

1. 把发布包里的 `RoadRepair` 文件夹（dll，以及附带的 CitiesHarmony.API.dll）拷到 `%LOCALAPPDATA%\Colossal Order\Cities_Skylines\Addons\Mods\`。
2. 需要先装 Harmony（CitiesHarmony），只读类 mod 除外。
3. 在「内容管理器 → 模组」里勾选。设置都在「选项 → 模组设置」，改了立即生效。

### 三、局限

- 实验里车常常没到就被收回，靠兜底修好；还需要更多实机测试。
- 修铁路的直升机按巡航高度直线飞，比巡航高度还高的楼不会绕开；还没实机测过。

### 四、下一步

遇到问题附上游戏的 `output_log.txt`，本 mod 的日志都带自己的前缀。
