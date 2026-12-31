#define MyAppName "ArchNativeViewer 原生天正建筑查看器"
#define MyAppShortName "ArchNativeViewer"
#ifndef MyAppVersion
  #define MyAppVersion "1.1.0"
#endif
#define MyAppPublisher "ArchNativeViewer"
#define MyAppExeName "ArchNativeViewer.exe"

[Setup]
AppId={{8F6E4A7B-3D91-4B28-9E55-6C4A1D2B8E01}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppShortName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppShortName}
DefaultGroupName={#MyAppShortName}
DisableProgramGroupPage=yes
AllowNoIcons=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..\release
OutputBaseFilename=ArchNativeViewer_Setup_v{#MyAppVersion}_x64
SetupIconFile=..\assets\arch_viewer.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
WizardStyle=modern
WizardImageFile=assets\wizard_side.bmp
WizardSmallImageFile=assets\wizard_small.bmp
WizardImageStretch=yes
Compression=lzma2/ultra64
SolidCompression=yes
LZMANumBlockThreads=4
CloseApplications=yes
RestartApplications=no
ChangesAssociations=yes
VersionInfoVersion={#MyAppVersion}.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoProductName={#MyAppName}
VersionInfoDescription={#MyAppName} 安装程序
VersionInfoCopyright=Copyright (c) 2026 ArchNativeViewer

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式（ArchNativeViewer 原生天正看图）"; GroupDescription: "附加任务："
Name: "contextmenu"; Description: "为 .dwg / .dxf 添加右键菜单「用 ArchNativeViewer 原生查看」（不覆盖天正/CAD默认打开方式）"; GroupDescription: "文件集成："

[Files]
Source: "staging\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "THIRD_PARTY_NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\ArchNativeViewer 原生天正看图"; Filename: "{app}\{#MyAppExeName}"; Comment: "独立零依赖原生天正建筑 CAD 查看器"
Name: "{group}\卸载 ArchNativeViewer"; Filename: "{uninstallexe}"
Name: "{autodesktop}\ArchNativeViewer 原生天正看图"; Filename: "{app}\{#MyAppExeName}"; Comment: "独立零依赖原生天正建筑 CAD 查看器"; Tasks: desktopicon

[Registry]
; Register in Windows "Open With" without hijacking default .dwg / .dxf file associations
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "{#MyAppName}"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}\DefaultIcon"; ValueType: string; ValueData: """{app}\{#MyAppExeName}"",0"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}\SupportedTypes"; ValueType: string; ValueName: ".dwg"; ValueData: ""; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}\SupportedTypes"; ValueType: string; ValueName: ".dxf"; ValueData: ""; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}\shell\open\command"; ValueType: string; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Flags: uninsdeletekey

; Optional non-destructive right-click context menu for .dwg and .dxf
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.dwg\shell\ArchNativeViewer"; ValueType: string; ValueData: "用 ArchNativeViewer 原生查看"; Tasks: contextmenu; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.dwg\shell\ArchNativeViewer"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppExeName}"",0"; Tasks: contextmenu; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.dwg\shell\ArchNativeViewer\command"; ValueType: string; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: contextmenu; Flags: uninsdeletekey

Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.dxf\shell\ArchNativeViewer"; ValueType: string; ValueData: "用 ArchNativeViewer 原生查看"; Tasks: contextmenu; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.dxf\shell\ArchNativeViewer"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppExeName}"",0"; Tasks: contextmenu; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.dxf\shell\ArchNativeViewer\command"; ValueType: string; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: contextmenu; Flags: uninsdeletekey

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "立即启动 ArchNativeViewer"; Flags: nowait postinstall skipifsilent
