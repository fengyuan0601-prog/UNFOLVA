Unicode true
!include "MUI2.nsh"
!include "FileFunc.nsh"
!include "LogicLib.nsh"
!ifndef PACKAGE_HASH
!error "Build with scripts/build-identity-helper.ps1."
!endif
!ifndef EMBEDDED_SCRIPT_INCLUDE
!error "Build the embedded identity script transport first."
!endif
!include "${EMBEDDED_SCRIPT_INCLUDE}"
Name "启匣 · Windows 11 菜单"
VIProductVersion "1.0.0.2"
VIAddVersionKey /LANG=2052 "ProductName" "启匣 UNFOLVA"
VIAddVersionKey /LANG=2052 "FileDescription" "启匣 · Windows 11 菜单登记助手"
VIAddVersionKey /LANG=2052 "FileVersion" "1.0.0.2"
VIAddVersionKey /LANG=2052 "LegalCopyright" "2026 IDEORIN contributors"
OutFile "${OUTPUT_FILE}"
!ifdef TRANSPORT_READONLY_PROBE
; Test binary has a distinct filename and cannot request elevation or register.
RequestExecutionLevel user
SilentInstall silent
!else
RequestExecutionLevel admin
!endif
ManifestDPIAware true
BrandingText "UNFOLVA · 个人菜单登记"
ShowInstDetails show
AutoCloseWindow true
Var InstallRoot
Var UserSid
Var Parameters
Var Result
Var PinRoot
Var PinPath
Var PinCount
Var PinHandle
Var PinInfo
!macro UnfolvaIdentityEnv NAME VALUE
 ; Pass runtime values via the plugin stack, never through System's parser.
 Push "${VALUE}"
 System::Call 'kernel32::SetEnvironmentVariableW(w "${NAME}", w s) i .r0'
 ${If} $0 == 0
  MessageBox MB_OK|MB_ICONSTOP "无法准备菜单登记环境，请关闭后重试。"
  SetErrorLevel 1
  Abort
 ${EndIf}
!macroend
!define MUI_ICON "${ICON_FILE}"
!define MUI_HEADERIMAGE
!define MUI_HEADERIMAGE_BITMAP "..\assets\installer-header.bmp"
!define MUI_HEADERIMAGE_RIGHT
!define MUI_HEADERIMAGE_BITMAP_STRETCH AspectFitHeight
!define MUI_INSTFILESPAGE_COLORS "18353C F7FAF9"
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"
SetFont /LANG=${LANG_SIMPCHINESE} "Microsoft YaHei UI" 10
Function PinIdentityInputs
 ; Hold non-reparse ancestors without delete sharing, then hold the package
 ; without write/delete sharing through hashing and Add-AppxPackage. Handles
 ; deliberately remain open until this short-lived helper process exits.
 ${GetRoot} "$InstallRoot" $PinRoot
 StrCpy $0 "$PinRoot" 2
 StrCmp $0 "\\" pin_failed
 StrCpy $0 "$PinRoot" 1 -1
 StrCmp $0 "\" +2
 StrCpy $PinRoot "$PinRoot\"
 StrLen $0 "$InstallRoot"
 ${If} $0 == 2
  StrCpy $InstallRoot "$InstallRoot\"
 ${EndIf}
 StrCmp $InstallRoot $PinRoot pin_failed
 StrCpy $PinPath "$InstallRoot"
 StrCpy $PinCount 0
 pin_collect:
 IntOp $PinCount $PinCount + 1
 ${If} $PinCount > 128
  Goto pin_failed
 ${EndIf}
 Push "$PinPath"
 StrCmp $PinPath $PinRoot pin_open
 ${GetParent} "$PinPath" $PinPath
 StrCmp $PinPath "" pin_failed
 StrLen $0 "$PinPath"
 ${If} $0 == 2
  StrCpy $PinPath "$PinPath\"
 ${EndIf}
 Goto pin_collect
 pin_open:
 System::Alloc 52
 Pop $PinInfo
 StrCmp $PinInfo 0 pin_failed
 pin_next:
 Pop $PinPath
 Push "$PinPath"
 System::Call 'kernel32::CreateFileW(w s, i 0x80, i 3, p 0, i 3, i 0x02200000, p 0) p .r0'
 StrCmp $0 -1 pin_failed
 StrCpy $PinHandle $0
 System::Call 'kernel32::GetFileInformationByHandle(p $PinHandle, p $PinInfo) i .r0'
 StrCmp $0 0 pin_failed
 System::Call '*$PinInfo(i .r0)'
 IntOp $1 $0 & 0x400
 StrCmp $1 0 +2
 Goto pin_failed
 IntOp $1 $0 & 0x10
 StrCmp $1 0 pin_failed
 IntOp $PinCount $PinCount - 1
 ${If} $PinCount > 0
  Goto pin_next
 ${EndIf}
 Push "$InstallRoot\Unfolva.Shell.personal.msix"
 System::Call 'kernel32::CreateFileW(w s, i 0x80000000, i 1, p 0, i 3, i 0x00200080, p 0) p .r0'
 StrCmp $0 -1 pin_failed
 StrCpy $PinHandle $0
 System::Call 'kernel32::GetFileInformationByHandle(p $PinHandle, p $PinInfo) i .r0'
 StrCmp $0 0 pin_failed
 System::Call '*$PinInfo(i .r0)'
 IntOp $0 $0 & 0x410
 StrCmp $0 0 +2
 Goto pin_failed
 System::Free $PinInfo
 StrCpy $PinInfo ""
 Return
 pin_failed:
 ${If} $PinInfo != ""
  System::Free $PinInfo
 ${EndIf}
 MessageBox MB_OK|MB_ICONSTOP "无法锁定菜单身份包或安装路径。请关闭占用程序，并从普通本地目录重新安装后重试。" /SD IDOK
 SetErrorLevel 1
 Abort
FunctionEnd
Function .onInit
 ${GetParameters} $Parameters
 ${GetOptions} $Parameters "/USER_SID=" $UserSid
 StrCmp $UserSid "" invalid
 ${GetParent} "$EXEDIR" $InstallRoot
 !ifdef TRANSPORT_READONLY_PROBE
 ${GetOptions} $Parameters "/PROBE_INSTALL_ROOT=" $0
 StrCmp $0 "" +2
 StrCpy $InstallRoot $0
 !endif
 IfFileExists "$InstallRoot\Ideorin.Archiver.exe" 0 invalid
 IfFileExists "$InstallRoot\Unfolva.Shell.personal.msix" 0 invalid
 CreateDirectory "E:\Codex\Temp"
 UnsafeStrCpy $TEMP "E:\Codex\Temp"
 Call PinIdentityInputs
 !insertmacro UnfolvaEmbeddedIdentityEnvironment
 !ifdef TRANSPORT_READONLY_PROBE
 !insertmacro UnfolvaIdentityEnv "UFA" "Status"
 !else
 !insertmacro UnfolvaIdentityEnv "UFA" "ElevatedInstall"
 !endif
 !insertmacro UnfolvaIdentityEnv "UFI" "$InstallRoot"
 !insertmacro UnfolvaIdentityEnv "UFU" "$UserSid"
 !insertmacro UnfolvaIdentityEnv "UFH" "${PACKAGE_HASH}"
 Return
 invalid:
 MessageBox MB_OK|MB_ICONINFORMATION "请从启匣的安装器或设置页启用新菜单。" /SD IDOK
 SetErrorLevel 1
 Quit
FunctionEnd
Section
 DetailPrint "正在登记未签名的个人菜单身份。"
 DetailPrint "Windows 默认文件类型仍由系统设置确认。"
 nsExec::ExecToLog /TIMEOUT=120000 '"$WINDIR\Sysnative\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand ${IDENTITY_WRAPPER}'
 Pop $Result
 ${If} $Result != 0
  DetailPrint "登记未完成。请保留上方错误信息；主程序可继续使用。"
  SetErrorLevel 1
  Abort
 ${EndIf}
 DetailPrint "登记完成。"
 SetErrorLevel 0
SectionEnd
