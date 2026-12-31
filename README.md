# ArchNativeViewer

独立、轻量、零外部依赖的 **Windows 原生天正建筑（TArch / T20）& CAD 图纸查看器与天正转 T3 工具**。

无需安装 AutoCAD、无需安装天正建筑、无需 ODA 运行库，不打散原图，直接从二进制 DWG / DXF 三股位流中原生解码建筑构件、花纹填充、布局视口与大地坐标总图。

---

## 核心特性

### 1. 原生天正全版本直读（不依赖天正、不打散原图）
- 支持 **DWG（R14–2024 / AC1015–AC1032）** 与 **DXF**，全面兼容 **天正 T8、T20 V2–V11+**（含明文二进制流、标准 Base-26 密文与 T20 V11 反序密文流）。
- 原生解码并精准还原建筑高频构件：
  - `TCH_WALL` / `TCH_CURTAIN_WALL`：直墙与弧形墙/弧形幕墙（精确左右墙厚、端头斜切/延伸修剪、门窗洞口自动扣减切口）
  - `TCH_OPENING`：门、窗、墙洞（直接复用 DWG 内嵌 2D 门窗图块 + 四象限翻转 + 宿主墙厚自适应 + 编号标注）
  - `TCH_COLUMN`：矩形柱、异形多边形柱与弧边柱
  - `TCH_AXIS_LABEL`：轴号组（支持 AC1018/AC1027/AC1032 多种布局与 DataMap 变体，精准定位轴号圈、引线与轴号文字）
  - `TCH_DIMENSION2` / `TCH_ELEVATION` / `TCH_DRAWINGNAME` / `TCH_DRAWINGINDEX` / `TCH_COORD`：连续尺寸标注、标高符号、双横线图名、索引符号、坐标标注
  - `TCH_RECTSTAIR` / `TCH_AUTOSTAIR` / `TCH_STEP` / `TCH_ASCENT`：双跑楼梯、单/双联自动扶梯、台阶、坡道
  - `TCH_ARROW` / `TCH_MULTILEADER` / `TCH_SLAB` / `TCH_TEXT` / `TCH_MTEXT` / `TCH_BLOCK_INSERT` 及 `AcDbProxyGraphic` 代理矢量流兜底
- **天正转 T3 通用格式**：离线一键将高版本天正图纸导出为标准 AutoCAD DWG/DXF（保留布局视口、图层、线宽与真实花纹填充），方便发给未安装天正的同事或其它 CAD 软件打开。

### 2. 高精度 CAD 矢量与布局渲染
- **完整花纹填充（HATCH）**：支持 `SOLID` 实心填充及 `ANSI31` / `ANSI33` / `CROSS` / `AR-CONC` / 混凝土 / 钢筋混凝土等真实图案填充与 `EvenOdd` 孤岛镂空裁剪。
- **精准曲线与线型线宽**：支持 FitPoints C² 三次样条插值、实体/图层/ByBlock 线宽与线型继承、多段线真实世界宽度（含渐变箭头）、`Wipeout` 严格绘制序遮罩、`LEADER` 自定义箭头块。
- **布局空间（PaperSpace）多视口**：支持矩形及多边形裁剪视口、视口独立冻结图层与旋转角度。
- **中国大地坐标总图支持**：原生支持 CGCS2000 毫米级大地坐标（高达 `1e11`），采用双精度相机偏移投影消除大坐标浮点抖动，并内置防离群点智能聚焦与多图框防过裁保护。

### 3. 极速加载引擎 & 二进制秒开缓存（`v1.1.0`）
- **多核并行 DWG 内核**：12 核并行 LZ77 解压 + 无锁多线程对象解码 + 零堆分配位读取 + 只读快速构建通道，将 60 MB 级重型地形总图冷开耗时压低至 **2.7～4.2 秒**，常规建筑平面图 **0.07～0.5 秒**。
- **极速本地二进制缓存**：自动在 `%LOCALAPPDATA%\ArchNativeViewer\cache` 后台缓存场景数据与 2D 空间索引（绝不污染原图目录），按路径 + 文件大小 + 修改时间严格防过期校验、512 MB 自动 LRU 清理，60 MB 大总图二次重开仅需 **60～120 ms（0.1 秒级秒开）**。
- **流畅看图交互**：SkiaSharp 批量合批 + CSR 2D 空间网格剔除 + 亚像素 LOD 抽稀；支持多标签页、模型/布局切换、图层管理、文字检索定位、连续测距/测面积（含 OSNAP 端点/圆心吸附）、深色/白底一键切换、高清 PNG 导出。

---

## 下载使用

前往本仓库的 [**Releases**](../../releases) 页面下载最新 Windows x64 成品：
- **安装包**（`ArchNativeViewer_Setup_v1.1.0_x64.exe`）：向导式安装，支持桌面快捷方式与右键菜单（不劫持现有 CAD/天正默认关联）。
- **单文件便携版**（`ArchNativeViewer.exe`）：无需安装、零外部依赖，双击即用。

---

## 从源码构建

环境要求：Windows x64 + [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)。

```powershell
# 克隆仓库
git clone https://github.com/liaojianxiong777-prog/ArchNativeViewer.git
cd ArchNativeViewer

# 编译运行
dotnet build ArchNativeViewer.sln -c Release
dotnet run --project src/ArchNativeViewer.App -c Release

# 发布单文件自包含便携版
dotnet publish src/ArchNativeViewer.App/ArchNativeViewer.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish/win-x64
```

---

## 目录结构

```text
ArchNativeViewer/
├── src/
│   ├── ArchNativeViewer.Core/   # DWG/DXF 场景构建、天正原生解码、转 T3、二进制缓存与 SkiaSharp 渲染引擎
│   └── ArchNativeViewer.App/    # .NET 9 WPF 桌面客户端
├── third_party/
│   └── ACadSharp/               # 基于 MIT 协议改进的 DWG/DXF 内核（含原始三股流捕获与多核并行加速）
├── tools/
│   └── TArchProbe/              # 命令行 DWG / 天正对象诊断与离线渲染工具
├── installer/                   # Inno Setup 安装包构建脚本与第三方开源声明
└── assets/                      # 应用图标资源
```

## 常用快捷键

- `Ctrl+O`：打开图纸（支持直接拖入 `.dwg` / `.dxf`）
- `滚轮`：以光标为中心缩放；`中键 / 右键拖拽`：平移；`双击中键` 或 `F`：全图适应
- `Z`：框选放大；`D`：测距；`A`：测面积；`S`：开关对象捕捉（OSNAP）；`Esc`：返回浏览模式
- `T`：深色/白底切换；`G`：网格；`W`：线宽显示；`Ctrl+E`：导出高清 PNG

## 开源许可

本项目采用 [MIT License](LICENSE) 开源；所使用的第三方开源组件许可声明见 [installer/THIRD_PARTY_NOTICES.txt](installer/THIRD_PARTY_NOTICES.txt)。
