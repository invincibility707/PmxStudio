# PmxStudio — 现代高性能 PMX 查看与编辑器

基于 **.NET 10 + WPF（暗色流体 UI）+ Direct3D 11（Vortice）+ 纯 C# SIMD 物理引擎** 开发的 Windows 原生独立可执行 PMX 2.0/2.1 查看与编辑工具。

## 核心亮点
- **原生 Direct3D 11 渲染引擎**：4x MSAA 硬件抗锯齿、GPU 实时蒙皮（完整支持 BDEF1/BDEF2/BDEF4/**SDEF 球面插值**/QDEF）、MMD Toon 阶梯着色（内嵌 10 套标准 Toon 渐进贴图）、Sphere 球面贴图（乘算/加算/SubTex）、背面法线外扩描边 Edge、2048×2048 PCF 方向光软阴影、异步并行 Magic-Byte 贴图解码（PNG/JPG/BMP/TGA/DDS/SPA/SPH）。
- **100% 无损 PMX 2.0/2.1 读写**：完整保留全部头部编码、追加 UV、SDEF、全部 10 种 Morph、6 种 Joint 与 PMX 2.1 SoftBody 字段；支持智能版本保存与原子写盘。
- **现代一体化工作台（支持拆出独立副视口）**：
  - 左侧 9 大类 PMX 数据面板（信息 / 零分配虚拟化 30 万行顶点表 / 贴图缩略图+显隐+多选批量材质 / 骨骼层级树与排序 / 实时滑条表情 / 显示框 / 刚体 / Joint / 软体），支持全局实时模糊搜索。
  - 右侧动态属性检视器（含刚体 16 组碰撞掩码勾选矩阵）、权重绘制面板、一键模型体检修复、差量命令历史撤销树（双击任意节点跳转）。
  - 底部 TransformView 控制栏：载入并播放 `.vmd` 动作（Shift-JIS + 三次贝塞尔插值）、FK/CCD-IK/付与亲实时解算、可一键开关的防炸模纯 C# SIMD XPBD 6DoF 刚体物理预览、一键将当前姿态烘焙为新基础网格（如 A-Pose 转 T-Pose）。
- **直击 PmxEditor 痛点的效率工具**：
  - 差量撤销栈（200 步低内存撤销）+ 后台定时防崩自动备份恢复。
  - **一键删件**：删除选中材质并自动清理孤立顶点、安全重排面与 Morph 索引。
  - 选区分离新材质、X 轴对称镜像骨骼/刚体/Joint（自动转换 `左↔右` / `_L↔_R`）、按骨骼轴自动赋权、跨模型权重转移、法线平均化、拓扑连通扩展选区。
  - **一键模型体检**：精准检出 6DoF 断链 Joint（MMD 崩模红牌项）、孤立顶点、非法权重和、骨骼父子循环、缺失贴图并支持一键修复或目录重定位。

## 快捷键速查（支持工具栏一键切换 PE 经典 / Blender 现代）
| 操作 | PE 经典键位 | Blender 现代键位 |
| --- | --- | --- |
| 旋转视角 | 右键拖拽 | 中键拖拽 / Alt+左键 |
| 平移视角 | 中键拖拽 / Shift+右键 | Shift+中键 |
| 缩放视角 | 滚轮 | 滚轮 |
| 显隐开关 | `X`顶点 / `N`法线 / `W`线框 / `B`骨骼 / `D`刚体 / `J`Joint / `H`轴 / `O`正交 / `M`切换视图 | 同左 |
| 选区工具 | `1`点选 / `2`框选 / `3`套索 / `Z`仅正面 / `Ctrl+Q`恢复上次选区 / `Ctrl+X`拓扑扩展 | 同左 |
| 权重笔刷 (`F6`) | 左键涂刷 / `Shift+左键`吸骨 / `Ctrl+左键`吸权重 / `Alt+滚轮`调半径 | 同左 |
| 视角预设 | 小键盘 `2`前 `8`背 `4`左 `6`右 `5`顶 `0`底 `9`重置 / `Ctrl+1/2/3`聚焦 | 同左 |
| 变换与动作 | `G`移 `R`旋 `S`缩 / `F9`TransformView / `Space`播停 / `Ctrl+P`物理 / `Ctrl+←/→`单帧 | 同左 |

## 本地编译与单文件发布
```powershell
dotnet test PmxStudio.sln -c Release
dotnet publish src\PmxStudio.App\PmxStudio.App.csproj -c Release -r win-x64 -o publish
```
