Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "x64.nsh"
!include "WinVer.nsh"
!define TITLE "启匣 UNFOLVA 1.0 公开版"
!define UNINSTALL "Software\Microsoft\Windows\CurrentVersion\Uninstall\UnfolvaPublic"
!define RUNTIME_URL "https://dotnet.microsoft.com/download/dotnet/10.0"
Name "${TITLE}"
OutFile "${OUTPUT_FILE}"
InstallDir "$LOCALAPPDATA\Programs\UNFOLVA-Public"
RequestExecutionLevel user
ManifestDPIAware true
SetFont "Microsoft YaHei UI" 10
SetCompressor /SOLID zlib
BrandingText "UNFOLVA · 本地处理，免费无广告"
VIProductVersion "1.0.0.0"
VIAddVersionKey /LANG=2052 "ProductName" "${TITLE}"
VIAddVersionKey /LANG=2052 "FileDescription" "启匣 UNFOLVA 公开版安装程序"
VIAddVersionKey /LANG=2052 "FileVersion" "1.0"
VIAddVersionKey /LANG=2052 "ProductVersion" "1.0"
VIAddVersionKey /LANG=2052 "LegalCopyright" "2026 IDEORIN contributors"

!define MUI_ABORTWARNING
!define MUI_ICON "..\assets\unfolva-icons\unfolva.ico"
!define MUI_UNICON "..\assets\unfolva-icons\unfolva.ico"
!define MUI_HEADERIMAGE
!define MUI_HEADERIMAGE_RIGHT
!define MUI_HEADERIMAGE_BITMAP "..\assets\installer-header.bmp"
!define MUI_HEADERIMAGE_BITMAP_STRETCH AspectFitHeight
!define MUI_WELCOMEFINISHPAGE_BITMAP "..\assets\installer-sidebar.bmp"
!define MUI_WELCOMEFINISHPAGE_BITMAP_STRETCH AspectFitHeight
!define MUI_BGCOLOR "F7FAF9"
!define MUI_TEXTCOLOR "18353C"
!define MUI_INSTFILESPAGE_COLORS "18353C F7FAF9"
!define MUI_WELCOMEPAGE_TITLE "欢迎使用启匣公开版"
!define MUI_WELCOMEPAGE_TEXT "本地压缩与解压 · 免费无广告$\r$\n$\r$\n此版本与启匣个人版并行安装。默认打开方式可在启匣的系统集成设置中配置。$\r$\n$\r$\n安装目录：$INSTDIR"
!define MUI_FINISHPAGE_TITLE "启匣公开版已安装"
!define MUI_FINISHPAGE_TEXT "从开始菜单打开“启匣 UNFOLVA 公开版”。$\r$\n$\r$\n安装目录中的 THIRD-PARTY-NOTICES.md 列出组件、许可与源码。"
!insertmacro MUI_PAGE_WELCOME
!define MUI_PAGE_HEADER_TEXT "许可说明"
!define MUI_PAGE_HEADER_SUBTEXT "启匣源码采用 MIT。第三方组件保留各自的许可。"
!define MUI_LICENSEPAGE_TEXT_TOP "以下为启匣自有源码的 MIT 许可。第三方完整许可与源码见安装目录中的 THIRD-PARTY-NOTICES.md。"
!define MUI_LICENSEPAGE_TEXT_BOTTOM "点击“下一步”继续安装。"
!define MUI_LICENSEPAGE_BUTTON "下一步(&N) >"
!insertmacro MUI_PAGE_LICENSE "..\LICENSE"
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

Function HasDesktopRuntime
  ; $0 = candidate dotnet root. $3 = 1 only if .NET Desktop 10 is present.
  StrCpy $3 0
  StrCmp $0 "" done
  IfFileExists "$0\dotnet.exe" 0 done
  ClearErrors
  FindFirst $1 $2 "$0\shared\Microsoft.WindowsDesktop.App\10.*"
  IfErrors done
  next:
    IfFileExists "$0\shared\Microsoft.WindowsDesktop.App\$2\PresentationFramework.dll" found
    ClearErrors
    FindNext $1 $2
    IfErrors close next
  found:
    StrCpy $3 1
  close:
    FindClose $1
  done:
FunctionEnd

!macro CheckPublicPath
  StrCpy $7 $INSTDIR
  ${Do}
    System::Call 'kernel32::GetFileAttributesW(w r7) i.r8'
    ${If} $8 != -1
      IntOp $9 $8 & 0x400
      ${If} $9 != 0
        MessageBox MB_OK|MB_ICONSTOP "公开版路径包含链接或重解析点，无法安全继续。位置：$7" /SD IDOK
        SetErrorLevel 5
        Abort
      ${EndIf}
    ${EndIf}
    ${GetParent} "$7" $8
    ${If} $8 == $7
      ${ExitDo}
    ${EndIf}
    StrCpy $7 $8
  ${LoopUntil} $7 == ""
!macroend

Function .onInit
  SetRegView 64
  SetShellVarContext current
  ${IfNot} ${RunningX64}
  ${OrIfNot} ${AtLeastWin10}
    MessageBox MB_OK|MB_ICONSTOP "此版本需要 Windows 10 或 Windows 11 x64。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  ; Fixed public-only path; ignore /D and never read a personal install path.
  StrCpy $INSTDIR "$LOCALAPPDATA\Programs\UNFOLVA-Public"
  IfFileExists "E:\Codex\Programs\." 0 +2
  StrCpy $INSTDIR "E:\Codex\Programs\UNFOLVA-Public"
  !insertmacro CheckPublicPath
  ReadEnvStr $0 "DOTNET_ROOT_X64"
  StrCmp $0 "" 0 +2
  ReadEnvStr $0 "DOTNET_ROOT"
  Call HasDesktopRuntime
  StrCmp $3 1 ready
  ReadRegStr $0 HKLM "SOFTWARE\dotnet\Setup\InstalledVersions\x64" "InstallLocation"
  Call HasDesktopRuntime
  StrCmp $3 1 ready
  StrCpy $0 "$PROGRAMFILES64\dotnet"
  Call HasDesktopRuntime
  StrCmp $3 1 ready
  MessageBox MB_YESNO|MB_ICONINFORMATION "请先从微软安装 .NET 10 Desktop Runtime（Windows x64），再运行启匣安装程序。$\r$\n$\r$\n打开微软官方下载页？" /SD IDNO IDNO noDownload
  ExecShell "open" "${RUNTIME_URL}"
  noDownload:
    SetErrorLevel 2
    Abort
  ready:
FunctionEnd

Section "启匣公开版"
  ; Avoid any partial update when files from an installed public version are locked.
  IfFileExists "$INSTDIR\Unfolva.Public.exe" 0 install
  MessageBox MB_OK|MB_ICONINFORMATION "启匣公开版已安装。若需要重新安装，请先从 Windows 设置卸载公开版。" /SD IDOK
  SetErrorLevel 3
  Abort
  install:
  SetOutPath "$INSTDIR"
  File /r "${PAYLOAD_DIR}\*"
  WriteUninstaller "$INSTDIR\Uninstall-Public.exe"
  CreateShortcut "$SMPROGRAMS\启匣 UNFOLVA 公开版.lnk" "$INSTDIR\Unfolva.Public.exe" "" "$INSTDIR\unfolva.ico"
  WriteRegStr HKCU "${UNINSTALL}" "DisplayName" "${TITLE}"
  WriteRegStr HKCU "${UNINSTALL}" "DisplayVersion" "1.0"
  WriteRegStr HKCU "${UNINSTALL}" "Publisher" "IDEORIN"
  WriteRegStr HKCU "${UNINSTALL}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINSTALL}" "UninstallString" '$\"$INSTDIR\Uninstall-Public.exe$\"'
  WriteRegStr HKCU "${UNINSTALL}" "DisplayIcon" '$\"$INSTDIR\unfolva.ico$\"'
  WriteRegDWORD HKCU "${UNINSTALL}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTALL}" "NoRepair" 1
SectionEnd

Function un.onInit
  SetRegView 64
  ReadRegStr $0 HKCU "${UNINSTALL}" "InstallLocation"
  StrCmp $INSTDIR $0 installed
    SetErrorLevel 6
    Abort
  installed:
FunctionEnd

Section "Uninstall"
  SetRegView 64
  SetShellVarContext current
  !insertmacro CheckPublicPath
  !include "PublicIntegrationCleanup.nsh"
  !include "${UNINSTALL_FILES}"
  Delete "$INSTDIR\Uninstall-Public.exe"
  RMDir "$INSTDIR"
  Delete "$SMPROGRAMS\启匣 UNFOLVA 公开版.lnk"
  DeleteRegKey HKCU "${UNINSTALL}"
SectionEnd
