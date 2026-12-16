# ai2-traffic 交接说明（2026-12-15）

分支 `ai2-traffic`。只新增文件，没动 `GameMain.cs`、场景、预制体。离线编译 0 错误，**未在 Unity/真机跑过**。

## 文件
- `Assets/Scripts/CarLibrary.cs` 车模加载（`Resources/Traffic/Cars/<id>.bytes` v3 + `Mats/*.mat` + `Assets/TrafficTex`），`Build(id, colour)`、`SetPaint`、`Wheels`。车名/真实参数在 `Resources/Traffic/catalog.txt`。
- `Assets/Scripts/CarLamps.cs` 车灯：大灯/尾灯/刹车/转向/倒车，夜间自动；近处 6 辆有真实聚光灯。外部设 `Brake/Reverse/Indicator/Hazard`。全部是模型自己的灯罩：有单独灯材质的直接用；灯画在车身贴图里的，离线按位置+贴图颜色把那几块面切出来单独发光，不额外加任何几何体。警灯同理（zone 5 红 / 6 蓝，`CarLamps.Strobe`）。
- `Assets/Scripts/TrafficSystem.cs` 车流：人附近街区生成、信号灯、前方有车/人/玩家车停、换道、被撞变刚体、抢车、`Route()` A* 寻路、`FindSpawnPoint()`。
- `Assets/Scripts/PedestrianSystem.cs` 人行道路人。
- `Assets/Scripts/WantedSystem.cs` 通缉 0–5 星、警车/便衣/SWAT 追捕、警笛（程序合成）、警灯、甩掉、被捕。
- `Assets/Scripts/GarageSystem.cs` 设置里的车库页：31 辆全列（豪车/普通/警车分组），选颜色、召唤；开局豪车停出生点路边（开关）。
- `Tools/traffic/prep_cars.py` + `cars.json` 离线把 Sketchfab glb 转成 .bytes；

## GameMain 接入（Rabbit / 下一个 AI）
1. 进深城：`TrafficSystem.EnsureFor(player)`；`PedestrianSystem.EnsureFor(player, 角色prefab[])`；`WantedSystem.EnsureFor(player)`；`GarageSystem.SpawnParked()`。切车/下车：各系统 `SetPlayer(t)`。离开：各 `Shutdown()`、`GarageSystem.ClearParked()`。
2. `PushableCar()` 循环前加：`if (TrafficSystem.TryGetPushable(c, out root, out mass, out body)) return true;`
3. 抢车：`var tc = TrafficSystem.Instance.FindHijackable(pos, 4f); var go = TrafficSystem.Instance.Hijack(tc);` 把 go 变成可驾驶 Vehicle（车头 +Z，`CarInfo` 有真实尺寸与 spec：质量/功率/极速/0-100），之后 `WantedSystem.ReportCrime(Crime.Hijack, pos)`；警车用 `HijackPolice`。
4. 撞人：`WantedSystem.ReportCrime(Crime.HitPedestrian, pos)`。被捕：`WantedSystem.OnBusted += ...`。
5. 设置页：加一个“车库”标签，里面调用 `GarageSystem.DrawPage(x, y, w, u)`（返回高度）；每帧 `if (GarageSystem.TakeSummon(out id, out col)) { var go = GarageSystem.Summon(id, col, playerPos, yaw); 变成 Vehicle }`。车流开关/数量：`TrafficSettings.Enabled/Count`；路人 `PedestrianSettings.Count`；通缉开关 `WantedSettings.Enabled`。
6. 玩家开的 CarLibrary 车：每帧设 `GetComponent<CarLamps>().Brake/Reverse/Indicator`；轮子 `CarLibrary.Wheels(go)` 转动/转向。
7. 撞墙弹开：GameMain `ImpactFeedback.WallRestitution` 建议 0.25→0.10。

## 车模（全部来自 Sketchfab，可商用许可，署名见 ATTRIBUTION.txt）
警用 3、豪车 15、普通 13，共 31。不要自己建模；要加车：在 Sketchfab 找 CC BY / CC0 的 glb，加到 cars.json 跑 prep_cars.py。下载要用登录态浏览器取 archives 链接（几分钟过期）。不可用：NC/ND 许可。

## 用户要求（仍有效）
真实物理；车流不全图、跟着人走；不要一堆一样的车；车不穿模、前方有车/人停；警车福特 SUV；所有车轮子会转、车灯要有；31 辆都进设置，能换色、召唤。

## 2026-12-16 重做车模（给 Rabbit）
- 车库豪车 8 辆：兰博基尼 Revuelto、布加迪 Chiron、迈凯伦 P1、保时捷 911 Turbo S、兰博基尼 Urus、奔驰 AMG G65、劳斯莱斯 库里南、特斯拉 Model 3 高性能版；警车：福特 PIU（新模型）+ BearCat。普通车全部删除，车流只刷豪车。
- 像 M4 一样能开：GameMain.BuildFleet 末尾加 `PlayerFleetBridge.Entries()` 循环（代码注释里有原样代码）；驾驶时每帧 `PlayerFleetBridge.DriveLamps(...)`；换色 `CarLibrary.SetPaint(v.visual.gameObject, c)`。
- 劳斯莱斯魅影/曜影轮毂不跟转：MakeVehicle 里 `v.RegisterWheels();` 后加 `WheelRimSync.Attach(v.visual);`。
- 车流前轮角度改为按真实转弯半径算，直路自动回正（BearCat 角度不对已修）。

### 12-16 晚 更新（ai2-traffic）
- 车库/车流豪车 8 辆：Revuelto、P1、Chiron、911 Turbo S(991)、Urus、G65、Model 3、Cullinan；警车 FPIU + BearCat。
- 修：P1 前脸白块、Model 3 引擎盖黑点、G65 格栅误亮/车头倒车灯。
- M4 检视开门：Unity 版一直没有（ClipLibrary 只有 wraith/dawn，m4.fbx 有 Door_L/Door_R 节点无动画），需 Rabbit 在 Fleet.SetInspect 里做程序开关门。
- 仍需 Rabbit 接：PlayerFleetBridge 循环 + 每帧 DriveLamps、MakeVehicle 后 WheelRimSync.Attach、设置里车库车与换色。未真机验。
