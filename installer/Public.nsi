Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "x64.nsh"
!include "WinVer.nsh"
!define VERSION "1.1.4"
!define TITLE "启匣 UNFOLVA 1.1.4 公开版"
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
VIProductVersion "1.1.4.0"
VIAddVersionKey /LANG=2052 "ProductName" "${TITLE}"
VIAddVersionKey /LANG=2052 "FileDescription" "启匣 UNFOLVA 公开版安装程序"
VIAddVersionKey /LANG=2052 "FileVersion" "${VERSION}"
VIAddVersionKey /LANG=2052 "ProductVersion" "${VERSION}"
VIAddVersionKey /LANG=2052 "LegalCopyright" "2026 IDEORIN contributors"

Var InstallParent
Var PreviousDir
Var PreviousVersion
Var RollbackDir
Var StageDir
Var UpgradeCommitted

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
!define MUI_WELCOMEPAGE_TEXT "本地压缩与解压 · 免费无广告$\r$\n$\r$\n安装前请关闭启匣公开版及其任务。从公开版 1.0、1.1、1.1.1、1.1.2 或 1.1.3 升级时会保留原设置、Windows 关联和可回退的旧程序文件。$\r$\n$\r$\n安装目录：$INSTDIR"
!define MUI_FINISHPAGE_TITLE "启匣公开版已安装"
!define MUI_FINISHPAGE_TEXT "从开始菜单打开“启匣 UNFOLVA 公开版”。$\r$\n$\r$\n升级时，旧版程序文件备份保存在安装目录旁的 UNFOLVA-Public-<旧版本>-Backup 文件夹。"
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

; A menu component that Explorer still had loaded at uninstall is parked here. A per-user
; uninstaller cannot schedule deletion at restart (that needs administrator rights), so it
; registers a one-time per-user RunOnce command instead, and every install or uninstall
; also removes whatever is no longer in use. The folder sits beside the program folder, on the
; same drive: a loaded file can only be renamed, and a move to another drive would copy it.
!define LEFTOVERS "$INSTDIR-Leftovers"
; Up to 1.1.1 the parked copy went to TEMP.
!define OLD_LEFTOVERS "$TEMP\Unfolva-Public-Leftovers"
!define RUNONCE "Software\Microsoft\Windows\CurrentVersion\RunOnce"
!macro CleanLeftovers
  Delete "${LEFTOVERS}\*.*"
  RMDir "${LEFTOVERS}"
  Delete "${OLD_LEFTOVERS}\*.*"
  RMDir "${OLD_LEFTOVERS}"
!macroend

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
  ReadRegStr $PreviousDir HKCU "${UNINSTALL}" "InstallLocation"
  ReadRegStr $PreviousVersion HKCU "${UNINSTALL}" "DisplayVersion"
  ${If} $PreviousDir != ""
    ; New installs always use the profile folder. 1.0 and 1.1 could also register this
    ; earlier fixed folder; it is accepted only as an existing registration to upgrade.
    ${If} $PreviousDir != "$LOCALAPPDATA\Programs\UNFOLVA-Public"
    ${AndIf} $PreviousDir != "E:\Codex\Programs\UNFOLVA-Public"
      MessageBox MB_OK|MB_ICONSTOP "现有公开版登记的目录无法验证。请先从 Windows 设置检查安装状态。" /SD IDOK
      SetErrorLevel 3
      Abort
    ${EndIf}
    StrCpy $INSTDIR $PreviousDir
  ${EndIf}
  !insertmacro CheckPublicPath
  ${GetParent} "$INSTDIR" $InstallParent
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
  StrCpy $StageDir ""
  StrCpy $RollbackDir ""
  StrCpy $UpgradeCommitted 0
  !insertmacro CleanLeftovers
  System::Call 'kernel32::GetFileAttributesW(w "$INSTDIR") i.r0'
  ${If} $0 != -1
    ; Only the public releases this build knows how to replace are upgraded in place.
    ${If} $PreviousVersion != "1.0"
    ${AndIf} $PreviousVersion != "1.1"
    ${AndIf} $PreviousVersion != "1.1.1"
    ${AndIf} $PreviousVersion != "1.1.2"
    ${AndIf} $PreviousVersion != "1.1.3"
    ${AndIf} $PreviousVersion != "${VERSION}" ; running the same version again repairs it
      StrCpy $PreviousVersion ""
    ${EndIf}
    ${If} $PreviousDir != $INSTDIR
    ${OrIf} $PreviousVersion == ""
    ${OrIfNot} ${FileExists} "$INSTDIR\Unfolva.Public.exe"
      MessageBox MB_OK|MB_ICONINFORMATION "安装目录已被占用，或已安装更新的版本。请从 Windows 设置检查启匣公开版。" /SD IDOK
      SetErrorLevel 3
      Abort
    ${EndIf}
    StrCpy $RollbackDir "$INSTDIR-$PreviousVersion-Backup"
    System::Call 'kernel32::GetFileAttributesW(w "$RollbackDir") i.r0'
    ; An earlier repair can leave the menu component behind while Explorer has it loaded. That must not block the next one.
    ${If} $PreviousVersion == "${VERSION}"
      StrCpy $1 2
      ${DoWhile} $0 != -1
        StrCpy $RollbackDir "$INSTDIR-$PreviousVersion-Backup-$1"
        System::Call 'kernel32::GetFileAttributesW(w "$RollbackDir") i.r0'
        IntOp $1 $1 + 1
      ${Loop}
    ${EndIf}
    ${If} $0 != -1
      MessageBox MB_OK|MB_ICONSTOP "已存在旧版 $PreviousVersion 的备份目录。请将它备份到其他位置后重试。$\r$\n$RollbackDir" /SD IDOK
      SetErrorLevel 3
      Abort
    ${EndIf}
  ${EndIf}

  ClearErrors
  CreateDirectory "$InstallParent"
  IfErrors stageFailed
  GetTempFileName $StageDir "$InstallParent"
  IfErrors stageFailed
  Delete "$StageDir"
  CreateDirectory "$StageDir"
  IfErrors stageFailed
  SetOutPath "$StageDir"
  File /r "${PAYLOAD_DIR}\*"
  IfErrors stageFailed
  WriteUninstaller "$StageDir\Uninstall-Public.exe"
  IfErrors stageFailed
  SetOutPath "$InstallParent"

  ${If} $RollbackDir != ""
    ClearErrors
    Rename "$INSTDIR" "$RollbackDir"
    IfErrors occupied
    StrCpy $UpgradeCommitted 1
  ${EndIf}
  ClearErrors
  Rename "$StageDir" "$INSTDIR"
  IfErrors rollback
  StrCpy $StageDir ""

  ClearErrors
  CreateShortcut "$SMPROGRAMS\启匣 UNFOLVA 公开版.lnk" "$INSTDIR\Unfolva.Public.exe" "" "$INSTDIR\unfolva.ico"
  WriteRegStr HKCU "${UNINSTALL}" "DisplayName" "${TITLE}"
  WriteRegStr HKCU "${UNINSTALL}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINSTALL}" "Publisher" "IDEORIN"
  WriteRegStr HKCU "${UNINSTALL}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINSTALL}" "UninstallString" '$\"$INSTDIR\Uninstall-Public.exe$\"'
  WriteRegStr HKCU "${UNINSTALL}" "DisplayIcon" '$\"$INSTDIR\unfolva.ico$\"'
  WriteRegDWORD HKCU "${UNINSTALL}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTALL}" "NoRepair" 1
  IfErrors metadataFailed
  ; After a repair the replaced copy is the same version, so it is no use as a rollback. Remove its program files;
  ; anything else that was in the folder stays there.
  ${If} $PreviousVersion == "${VERSION}"
  ${AndIf} $RollbackDir != ""
    StrCpy $0 $INSTDIR
    StrCpy $INSTDIR $RollbackDir
    !include "${UNINSTALL_FILES}"
    Delete "$INSTDIR\Uninstall-Public.exe"
    RMDir "$INSTDIR"
    StrCpy $INSTDIR $0
  ${EndIf}
  ; Windows 11 top-level menu: offered in an interactive install when it is not yet enabled for this
  ; folder (state 11). Enabling needs administrator approval, so a silent install never asks; it can
  ; also be enabled later in Settings.
  ${IfNot} ${Silent}
    ExecWait '"$INSTDIR\Unfolva.Public.exe" --win11-menu-state' $0
    ${If} $0 == 11
      MessageBox MB_YESNO|MB_ICONQUESTION "启用 Windows 11 右键菜单？$\r$\n$\r$\n启用后，右键文件或文件夹即可直接看到启匣公开版，不必点“显示更多选项”。Windows 会请求一次管理员确认。$\r$\n$\r$\n也可以稍后在“设置与关于 → 系统集成”中启用。" IDNO done
      ExecWait '"$INSTDIR\Unfolva.Public.exe" --enable-win11-menu' $0
      ${If} $0 == 1
        MessageBox MB_OK|MB_ICONINFORMATION "未获得管理员确认，Windows 11 右键菜单未启用。可稍后在设置中启用。"
      ${ElseIf} $0 != 0
        MessageBox MB_OK|MB_ICONEXCLAMATION "Windows 没有完成右键菜单登记。启匣公开版已正常安装，可稍后在设置中重试。"
      ${EndIf}
    ${EndIf}
  ${EndIf}
  Goto done

  stageFailed:
    SetOutPath "$InstallParent"
    ${If} $StageDir != ""
      RMDir /r "$StageDir"
    ${EndIf}
    MessageBox MB_OK|MB_ICONSTOP "未能准备安装文件。请检查剩余空间与目录权限。" /SD IDOK
    SetErrorLevel 7
    Abort

  occupied:
    RMDir /r "$StageDir"
    MessageBox MB_OK|MB_ICONSTOP "现有公开版仍被占用。请关闭公开版窗口及任务后重试。若资源管理器仍使用菜单组件，可稍后重试。" /SD IDOK
    SetErrorLevel 8
    Abort

  rollback:
    ${If} $UpgradeCommitted == 1
      ClearErrors
      Rename "$RollbackDir" "$INSTDIR"
      IfErrors recoveryRequired
    ${EndIf}
    Goto stageFailed

  metadataFailed:
    MessageBox MB_OK|MB_ICONSTOP "程序文件已复制，但 Windows 安装登记未完成。旧版备份路径：$RollbackDir" /SD IDOK
    SetErrorLevel 9
    Abort

  recoveryRequired:
    MessageBox MB_OK|MB_ICONSTOP "安装未完成。原公开版文件仍在 $RollbackDir。关闭占用该目录的程序后可将其改回原目录。" /SD IDOK
    SetErrorLevel 10
    Abort

  done:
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
  ; Unregister the Windows 11 menu while the program is still here; it removes only a registration
  ; bound to this folder and needs no administrator approval.
  ${If} ${FileExists} "$INSTDIR\Unfolva.Public.exe"
    ExecWait '"$INSTDIR\Unfolva.Public.exe" --remove-win11-menu' $0
    ${If} $0 != 0
      MessageBox MB_OK|MB_ICONEXCLAMATION "未能移除 Windows 11 右键菜单登记。卸载将继续；之后重新安装启匣公开版并再次卸载即可清除该登记。" /SD IDOK
    ${EndIf}
  ${EndIf}
  ; Explorer keeps the menu component loaded until it restarts. A loaded DLL cannot be
  ; deleted but can be moved, so park it in the leftovers folder; the program folder
  ; itself is removed now and the parked copy at the next sign-in.
  !insertmacro CleanLeftovers
  ClearErrors
  Delete "$INSTDIR\Unfolva.Public.Shell.dll"
  ${If} ${FileExists} "$INSTDIR\Unfolva.Public.Shell.dll"
    CreateDirectory "${LEFTOVERS}"
    GetTempFileName $0 "${LEFTOVERS}"
    Delete "$0"
    ; MoveFileEx without MOVEFILE_COPY_ALLOWED renames only; it never leaves a copy behind.
    System::Call 'kernel32::MoveFileExW(w "$INSTDIR\Unfolva.Public.Shell.dll", w "$0", i 0) i.r1'
    ${If} $1 != 0
      WriteRegStr HKCU "${RUNONCE}" "UnfolvaPublicCleanup" '"$SYSDIR\cmd.exe" /d /c rd /s /q "${LEFTOVERS}"'
    ${EndIf}
  ${EndIf}
  !include "${UNINSTALL_FILES}"
  Delete "$INSTDIR\Uninstall-Public.exe"
  RMDir /REBOOTOK "$INSTDIR"
  Delete "$SMPROGRAMS\启匣 UNFOLVA 公开版.lnk"
  DeleteRegKey HKCU "${UNINSTALL}"
SectionEnd
