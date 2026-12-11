; OpenPhoneLink (手机互联) Windows Installer Script for Inno Setup 6
; Build via: ISCC.exe /DAppVersion=2.1.0 installer\OpenPhoneLink.iss

#ifndef AppVersion
  #define AppVersion "2.1.0"
#endif

#define AppName "OpenPhoneLink 手机互联"
#define AppShortName "手机互联"
#define AppPublisher "OpenPhoneLink"
#define AppURL "https://github.com/luckinov/open-phone-link"
#define AppExeName "PhoneBridgePc.exe"
#define PublishDir "..\publish"
#define OutputDir "..\release"

[Setup]
AppId={{9F2D7B4A-8C31-4E56-A9D2-7E4B6C1F8A20}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} v{#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
DefaultDirName={autopf}\OpenPhoneLink
DefaultGroupName={#AppName}
AllowNoIcons=yes
; No Administrator privileges required by default (installs to %LOCALAPPDATA%\Programs\OpenPhoneLink),
; while allowing users to choose system-wide installation in the wizard dialog.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir={#OutputDir}
OutputBaseFilename=OpenPhoneLink-Setup-v{#AppVersion}
SetupIconFile=..\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName} ({#AppVersion})
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
CloseApplicationsFilter=PhoneBridgePc.exe,scrcpy.exe
RestartApplications=no
DisableProgramGroupPage=yes

[Languages]
; Prefer Simplified Chinese if installed in Inno Setup Languages folder or local installer directory;
; gracefully fall back to built-in Default.isl so ISCC never fails on a clean Inno Setup install.
#if FileExists(CompilerPath + "Languages\ChineseSimplified.isl")
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#elif FileExists("ChineseSimplified.isl")
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"
#else
Name: "english"; MessagesFile: "compiler:Default.isl"
#endif

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式「{#AppShortName}」 (Create Desktop Shortcut)"; GroupDescription: "快捷方式选项:"

[Files]
; Core PC application, managed DLLs, tools\scrcpy\*, and mobile\OpenPhoneLink-Android.apk (if present).
; Note: Explicitly exclude tools\vbcable\* to respect VB-Audio's redistribution license.
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "tools\vbcable\*,tools\vbcable,*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppShortName} (OpenPhoneLink)"; Filename: "{app}\{#AppExeName}"; Comment: "手机与 PC 无线麦克风 / 手机声音播放中心"
Name: "{group}\卸载 {#AppShortName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppShortName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon; Comment: "手机互联（OpenPhoneLink）"

[Run]
Filename: "{app}\{#AppExeName}"; Description: "立即启动 {#AppShortName} (OpenPhoneLink)"; Flags: nowait postinstall skipifsilent
Filename: "https://vb-audio.com/Cable/"; Description: "打开 VB-CABLE 官网安装虚拟麦克风驱动（首次使用手机麦推荐）"; Flags: shellexec postinstall skipifsilent unchecked
