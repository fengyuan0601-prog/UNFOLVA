Unicode true
!include "MUI2.nsh"
!include "FileFunc.nsh"
!include "Sections.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
!include "WinVer.nsh"
!ifndef PAYLOAD_DIR
!error "Build with scripts/package.ps1 and an explicit payload directory."
!endif
!ifndef OUTPUT_FILE
!error "OUTPUT_FILE is required."
!endif
!ifndef REQUIRE_DESKTOP_RUNTIME
!define REQUIRE_DESKTOP_RUNTIME 1
!endif
!ifndef MODERN_MENU_AVAILABLE
!define MODERN_MENU_AVAILABLE 0
!endif
!ifndef RELEASE_LABEL
!define RELEASE_LABEL "个人版"
!endif
!ifndef CANDIDATE_BUILD
!define CANDIDATE_BUILD 0
!endif
!define PRODUCT_DISPLAY_VERSION "1.0"
!define UPGRADE_FILE_TIMEOUT 300000
Name "启匣 UNFOLVA ${PRODUCT_DISPLAY_VERSION} ${RELEASE_LABEL}"
ManifestDPIAware true
SetFont "Microsoft YaHei UI" 10
BrandingText "UNFOLVA · 本地处理，免费无广告"
OutFile "${OUTPUT_FILE}"
InstallDir "E:\Codex\Programs\UNFOLVA"
RequestExecutionLevel user
SetCompressor /SOLID zlib
Icon "..\assets\unfolva-icons\unfolva.ico"
UninstallIcon "..\assets\unfolva-icons\unfolva.ico"
VIProductVersion "1.0.0.0"
VIAddVersionKey /LANG=2052 "ProductName" "启匣 UNFOLVA"
VIAddVersionKey /LANG=2052 "FileDescription" "启匣压缩与解压工具 · ${RELEASE_LABEL}安装器"
VIAddVersionKey /LANG=2052 "FileVersion" "1.0.0"
VIAddVersionKey /LANG=2052 "ProductVersion" "${PRODUCT_DISPLAY_VERSION}"
VIAddVersionKey /LANG=2052 "LegalCopyright" "2026 IDEORIN contributors"
Var PowerShellExe
Var PreviousInstall
Var TempInstall
Var StateFile
Var ResultFile
Var ResultCode
Var ErrorMessage
Var MenuChoice
Var OpenChoice
Var ModernChoice
Var DeleteFailed
Var UpgradeCommitted
Var ModernMenuPending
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
!define MUI_WELCOMEPAGE_TITLE "欢迎使用启匣"
!if ${CANDIDATE_BUILD} = 1
!define MUI_WELCOMEPAGE_TEXT "让文件，井然有序。$\r$\n$\r$\n这是 R26 个人候选版，用于新增格式验收。界面与安装验收尚未完成；日常使用请保留已验收的 R25。$\r$\n$\r$\n安装会升级现有启匣，请先关闭启匣及其任务。默认打开方式由 Windows 设置确认；启用未签名的新右键菜单时，需要确认 Windows 管理员提示。"
!else
!define MUI_WELCOMEPAGE_TEXT "让文件，井然有序。$\r$\n$\r$\n压缩与解压 · 本地处理 · 免费无广告$\r$\n$\r$\n这是供你本机使用的个人版。安装前请关闭启匣及其任务。$\r$\n$\r$\n升级在 E 盘保留旧文件备份。默认打开方式由 Windows 设置确认；启用未签名的新右键菜单时，需要确认 Windows 管理员提示。"
!endif
!define MUI_FINISHPAGE_TITLE "启匣已安装"
!if ${CANDIDATE_BUILD} = 1
!define MUI_FINISHPAGE_TEXT "R26 个人候选版已安装。$\r$\n$\r$\n此构建用于新增格式验收，不能用 R25 的验收记录代替本版检查。新增范围与待验项目见安装目录中的 docs\FORMAT-EXPANSION-R26.md。"
!else
!define MUI_FINISHPAGE_TEXT "感谢使用启匣。$\r$\n$\r$\n你可以从开始菜单打开软件。在 Windows 默认应用设置中，为 ZIP、7z、RAR 等格式选择启匣。$\r$\n$\r$\n本版本供个人使用。已验收范围和使用说明见安装目录中的文档。"
!endif
!insertmacro MUI_PAGE_WELCOME
!define MUI_PAGE_HEADER_TEXT "许可说明"
!define MUI_PAGE_HEADER_SUBTEXT "自有源码采用 MIT；第三方组件保留各自许可。"
!define MUI_LICENSEPAGE_TEXT_TOP "以下为启匣自有源码的 MIT 许可。第三方许可和完整说明会随程序安装，详见 licenses 与 THIRD-PARTY-NOTICES.md。"
!define MUI_LICENSEPAGE_TEXT_BOTTOM "本页提供许可信息，不附加终端用户协议。点击“下一步”继续安装。"
!define MUI_LICENSEPAGE_BUTTON "下一步(&N) >"
!insertmacro MUI_PAGE_LICENSE "..\LICENSE"
!insertmacro MUI_PAGE_COMPONENTS
!define MUI_DIRECTORYPAGE_TEXT_TOP "首次安装可用“浏览”选择目录。已有安装将原地升级并保留原目录；升级时不能更改目录。单击“安装”继续。"
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!define MUI_PAGE_CUSTOMFUNCTION_SHOW ShowInstallFinish
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"
SetFont /LANG=${LANG_SIMPCHINESE} "Microsoft YaHei UI" 10

Function .onVerifyInstDir
 ${GetFileName} "$INSTDIR" $R0
 StrCmp $R0 "" 0 +2
 Abort
 StrCmp $PreviousInstall "" verified
 StrCmp $PreviousInstall $INSTDIR verified
 Abort
 verified:
FunctionEnd

Function ShowInstallFinish
 StrCmp $ModernMenuPending "1" 0 finish_text_done
 SendMessage $mui.FinishPage.Text ${WM_SETTEXT} 0 "STR:主程序已安装，可以开始使用。$\r$\n$\r$\nWindows 11 新菜单登记未完成。请打开启匣“设置与关于 → 系统集成”，点击“启用新菜单”重试。$\r$\n$\r$\n默认打开方式由 Windows 设置确认。诊断记录保存在 E:\CHATGPT\Ideorin.Archiver\InstallerLogs。"
 finish_text_done:
FunctionEnd

Function .onInstSuccess
 StrCmp $UpgradeCommitted "1" 0 cleanup_done
 nsExec::Exec /TIMEOUT=${UPGRADE_FILE_TIMEOUT} '"$PowerShellExe" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "$TempInstall\InstallerSupport.ps1" -Action CleanupUpgrade -InstallDirectory "$INSTDIR" -StateFile "$StateFile"'
 Pop $R8
 StrCmp $R8 "0" cleanup_staging
 DetailPrint "旧版本的临时回滚文件已保留，供后续检查。"
 Goto cleanup_done
 cleanup_staging:
 ; Failure paths keep their diagnostic and rollback files.
 Delete "$TempInstall\InstallerSupport.ps1"
 Delete "$TempInstall\legacy-0.1-owned.txt"
 Delete "$TempInstall\new-owned.txt"
 Delete "$TempInstall\Unfolva.Shell.identity.msix"
 Delete "$TempInstall\Unfolva.Shell.personal.msix"
 Delete "$StateFile"
 Delete "$ResultFile"
 RMDir "$TempInstall"
 ClearErrors
 cleanup_done:
 StrCmp $ModernMenuPending "1" 0 success_done
 SetErrorLevel 2
 success_done:
FunctionEnd

Function InstallerFailure
 StrCmp $UpgradeCommitted "1" rollback_done
 nsExec::Exec /TIMEOUT=${UPGRADE_FILE_TIMEOUT} '"$PowerShellExe" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "$TempInstall\InstallerSupport.ps1" -Action RollbackUpgrade -InstallDirectory "$INSTDIR" -StateFile "$StateFile"'
 Pop $R8
 rollback_done:
 FileOpen $R9 "$TempInstall\install-failure.txt" w
 FileWriteUTF16LE $R9 "PS=$PowerShellExe; INST=$INSTDIR; result=$ResultCode; menu=$MenuChoice; open=$OpenChoice; modern=$ModernChoice"
 FileClose $R9
 StrCpy $ErrorMessage "安装未完成；文件或集成检查失败。"
 ClearErrors
 FileOpen $R0 "$ResultFile" r
 IfErrors fallback_result
 FileReadUTF16LE $R0 $ErrorMessage
 FileClose $R0
 Goto result_ready
 fallback_result:
 StrCpy $ResultFile "$TempInstall\install-failure.txt"
 result_ready:
 StrCmp $ErrorMessage "OK" 0 +2
 StrCpy $ErrorMessage "安装未完成；文件写入或集成检查失败。请查看详细结果，未确认成功。"
 MessageBox MB_OK|MB_ICONSTOP "$ErrorMessage$\r$\n详细结果：$ResultFile" /SD IDOK
 SetErrorLevel 1
 Abort
FunctionEnd

Section "主程序（必选）" Main
 SectionIn RO
 System::Call 'kernel32::GetFullPathNameW(w "$INSTDIR", i 1024, w .r8, p 0) i .r9'
 StrCmp $9 "0" fail
 StrCpy $INSTDIR $8
 SectionGetFlags 1 $MenuChoice
 IntOp $MenuChoice $MenuChoice & ${SF_SELECTED}
 SectionGetFlags 2 $OpenChoice
 IntOp $OpenChoice $OpenChoice & ${SF_SELECTED}
 SectionGetFlags 3 $ModernChoice
 IntOp $ModernChoice $ModernChoice & ${SF_SELECTED}
 ClearErrors
 Delete "$ResultFile"
 ClearErrors
 nsExec::Exec /TIMEOUT=60000 '"$PowerShellExe" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "$TempInstall\InstallerSupport.ps1" -Action PreflightInstall -InstallDirectory "$INSTDIR" -StateFile "$StateFile" -ResultFile "$ResultFile" -Menu $MenuChoice -OpenWith $OpenChoice -Modern $ModernChoice -RequireDesktopRuntime ${REQUIRE_DESKTOP_RUNTIME}'
 Pop $ResultCode
 IfErrors fail
 StrCmp $ResultCode "0" 0 fail
 StrCmp $PreviousInstall "" install_files
 IfFileExists "$INSTDIR\Uninstall.exe" 0 fail
 Delete "$ResultFile"
 ClearErrors
 DetailPrint "正在备份旧版本文件，以便安装失败时恢复。"
 nsExec::Exec /TIMEOUT=${UPGRADE_FILE_TIMEOUT} '"$PowerShellExe" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "$TempInstall\InstallerSupport.ps1" -Action PrepareUpgrade -InstallDirectory "$INSTDIR" -StateFile "$StateFile" -ResultFile "$ResultFile"'
 Pop $ResultCode
 IfErrors fail
 StrCmp $ResultCode "0" 0 fail
 Delete "$ResultFile"
 ClearErrors
 nsExec::Exec /TIMEOUT=${UPGRADE_FILE_TIMEOUT} '"$PowerShellExe" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "$TempInstall\InstallerSupport.ps1" -Action VerifyUpgrade -InstallDirectory "$INSTDIR" -StateFile "$StateFile" -ResultFile "$ResultFile"'
 Pop $ResultCode
 IfErrors fail
 StrCmp $ResultCode "0" 0 fail
 install_files:
 SetOutPath "$INSTDIR"
 ClearErrors
 WriteUninstaller "$INSTDIR\Uninstall.exe"
 WriteRegStr HKCU "Software\IDEORIN\Unfolva" "InstallDir" "$INSTDIR"
 WriteRegStr HKCU "Software\IDEORIN\Unfolva" "UnfolvaOwner" "$INSTDIR"
 WriteRegStr HKCU "Software\IDEORIN\Unfolva" "Version" "1.0.0"
 WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Unfolva" "DisplayName" "启匣 UNFOLVA ${PRODUCT_DISPLAY_VERSION} ${RELEASE_LABEL}"
 WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Unfolva" "DisplayVersion" "${PRODUCT_DISPLAY_VERSION}"
 WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Unfolva" "Publisher" "IDEORIN"
 WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Unfolva" "UnfolvaOwner" "$INSTDIR"
 WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Unfolva" "UninstallString" '$\"$INSTDIR\Uninstall.exe$\"'
 WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Unfolva" "DisplayIcon" "$INSTDIR\unfolva.ico"
 WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Unfolva" "NoModify" 1
 WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Unfolva" "NoRepair" 1
 File /oname=InstallerSupport.ps1 "InstallerSupport.ps1"
 File /oname=unfolva-owned-files.txt "${PACKAGE_WORK}\owned-files.txt"
 File /r "${PAYLOAD_DIR}\*"
 IfErrors fail
 WriteINIStr "$INSTDIR\.unfolva-install.ini" "Unfolva" "Version" "1.0.0"
 CreateDirectory "$SMPROGRAMS\启匣 UNFOLVA"
 CreateShortcut "$SMPROGRAMS\启匣 UNFOLVA\启匣.lnk" "$INSTDIR\Ideorin.Archiver.exe" "" "$INSTDIR\unfolva.ico"
 CreateShortcut "$SMPROGRAMS\启匣 UNFOLVA\卸载.lnk" "$INSTDIR\Uninstall.exe"
 IfErrors fail
 StrCpy $UpgradeCommitted "1"
 Goto main_done
 fail:
 Call InstallerFailure
 main_done:
SectionEnd

Section /o "传统右键菜单" Menu
SectionEnd
Section "文件打开候选" OpenWith
SectionEnd
!if ${MODERN_MENU_AVAILABLE} == 1
Section /o "Windows 11 新菜单" ModernMenu
!else if ${MODERN_MENU_AVAILABLE} == 2
Section /o "Windows 11 新菜单" ModernMenu
!else
Section /o "Windows 11 新菜单" ModernMenu
!endif
SectionEnd
Section "-完成集成" FinishIntegration
 Delete "$ResultFile"
 ClearErrors
 nsExec::Exec /TIMEOUT=300000 '"$PowerShellExe" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "$TempInstall\InstallerSupport.ps1" -Action Register -InstallDirectory "$INSTDIR" -StateFile "$StateFile" -ResultFile "$ResultFile" -Menu $MenuChoice -OpenWith $OpenChoice -Modern $ModernChoice'
 Pop $ResultCode
 IfErrors registration_failed
 StrCmp $ResultCode "2" registration_pending
 StrCmp $ResultCode "0" 0 registration_failed
 System::Call 'shell32::SHChangeNotify(i 0x08000000, i 0, p 0, p 0)'
 SetErrorLevel 0
 Goto registration_done
 registration_pending:
 StrCmp $UpgradeCommitted "1" 0 registration_failed
 StrCmp $ModernChoice "1" 0 registration_failed
 ClearErrors
 FileOpen $R0 "$ResultFile" r
 IfErrors registration_failed
 FileReadUTF16LE $R0 $R1
 FileClose $R0
 StrCmp $R1 "MODERN_MENU_PENDING$\r$\n" 0 registration_failed
 StrCpy $ModernMenuPending "1"
 DetailPrint "主程序已安装；Windows 11 新菜单待启用，可在设置与关于 → 系统集成中重试。"
 SetErrorLevel 2
 Goto registration_done
 registration_failed:
 Call InstallerFailure
 registration_done:
SectionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
 !if ${REQUIRE_DESKTOP_RUNTIME} == 1
 !insertmacro MUI_DESCRIPTION_TEXT ${Main} "压缩与解压主程序。需要 .NET 10 桌面运行时 x64；安装器只检测，不自动下载。"
 !else
 !insertmacro MUI_DESCRIPTION_TEXT ${Main} "压缩与解压主程序，包含运行所需组件，安装后即可使用。"
 !endif
 !insertmacro MUI_DESCRIPTION_TEXT ${Menu} "在资源管理器的“显示更多选项”中提供压缩与解压入口。"
 !insertmacro MUI_DESCRIPTION_TEXT ${OpenWith} "将 ZIP、7z、RAR 等加入“打开方式”和默认应用候选。默认选择由 Windows 设置确认。"
 !if ${MODERN_MENU_AVAILABLE} == 2
 !insertmacro MUI_DESCRIPTION_TEXT ${ModernMenu} "个人未签名模式，需要手动确认 Windows 管理员提示。是否可用以实际登记和菜单验收为准。"
 !else if ${MODERN_MENU_AVAILABLE} == 1
 !insertmacro MUI_DESCRIPTION_TEXT ${ModernMenu} "登记已提供的可信签名身份包，在 Windows 11 新菜单提供入口。"
 !else
 !insertmacro MUI_DESCRIPTION_TEXT ${ModernMenu} "当前包未提供可登记的菜单身份，此选项不可用。"
 !endif
!insertmacro MUI_FUNCTION_DESCRIPTION_END

Function .onInit
 CreateDirectory "E:\Codex\Temp"
 UnsafeStrCpy $TEMP "E:\Codex\Temp"
 ${IfNot} ${RunningX64}
 MessageBox MB_OK|MB_ICONSTOP "此安装包需要 Windows 10/11 x64。" /SD IDOK
 SetErrorLevel 1
 Quit
 ${EndIf}
 ${IfNot} ${AtLeastWin10}
 MessageBox MB_OK|MB_ICONSTOP "此安装包需要 Windows 10/11 x64。" /SD IDOK
 SetErrorLevel 1
 Quit
 ${EndIf}
 SetRegView 64

 System::Call 'kernel32::SetEnvironmentVariableW(w "TEMP", w "E:\Codex\Temp")'
 System::Call 'kernel32::SetEnvironmentVariableW(w "TMP", w "E:\Codex\Temp")'
 StrCpy $PowerShellExe "$WINDIR\Sysnative\WindowsPowerShell\v1.0\powershell.exe"
 CreateDirectory "E:\Codex\Temp"
 GetTempFileName $TempInstall "E:\Codex\Temp"
 Delete "$TempInstall"
 CreateDirectory "$TempInstall"
 StrCpy $StateFile "$TempInstall\state.json"
 StrCpy $ResultFile "$TempInstall\result.txt"
 SetOutPath "$TempInstall"
 File /oname=InstallerSupport.ps1 "InstallerSupport.ps1"
 File /oname=legacy-0.1-owned.txt "legacy-0.1-owned.txt"
 File /oname=new-owned.txt "${PACKAGE_WORK}\owned-files.txt"
 File /nonfatal /oname=Unfolva.Shell.identity.msix "${PAYLOAD_DIR}\Unfolva.Shell.identity.msix"
 File /nonfatal /oname=Unfolva.Shell.personal.msix "${PAYLOAD_DIR}\Unfolva.Shell.personal.msix"
 ReadRegStr $PreviousInstall HKCU "Software\IDEORIN\Unfolva" "InstallDir"
 ; New installations offer association registration by default. Existing
 ; installations inherit the actual registration rather than forcing it on.
 StrCmp $PreviousInstall "" fresh_openwith
 !insertmacro UnselectSection ${OpenWith}
 fresh_openwith:
 ${GetParameters} $R0
 ClearErrors
 System::Call 'kernel32::GetCommandLineW() w .r7'
 ${GetOptions} $7 "/D=" $R1
 IfErrors 0 explicit_dir
 StrCmp $PreviousInstall "" explicit_dir
 StrCpy $INSTDIR $PreviousInstall
 explicit_dir:
 ; Inspect current registrations so changes made later in Settings are inherited.
 StrCpy $R1 "0"
 ReadRegStr $R2 HKCU "Software\Classes\CLSID\{9CA1CB78-282D-4E44-A06B-4CD96342D6EA}\InprocServer32" ""
 ${If} $R2 == "$PreviousInstall\Unfolva.Shell.dll"
 ReadRegStr $R3 HKCU "Software\Classes\CLSID\{9CA1CB78-282D-4E44-A06B-4CD96342D6EA}" "UnfolvaOwner"
 ${If} $R3 == ""
 StrCpy $R1 "1"
 ${ElseIf} $R3 == $PreviousInstall
 StrCpy $R1 "1"
 ${EndIf}
 ${EndIf}
 ${If} $R1 == "1"
 !insertmacro SelectSection ${Menu}
 ${EndIf}
 StrCpy $R1 "0"
 ReadRegStr $R2 HKCU "Software\Classes\Applications\Ideorin.Archiver.exe\shell\open\command" ""
 ${If} $R2 == '$\"$PreviousInstall\Ideorin.Archiver.exe$\" $\"%1$\"'
 ReadRegStr $R3 HKCU "Software\Classes\Applications\Ideorin.Archiver.exe" "UnfolvaOwner"
 ${If} $R3 == ""
 StrCpy $R1 "1"
 ${ElseIf} $R3 == $PreviousInstall
 StrCpy $R1 "1"
 ${EndIf}
 ${EndIf}
 ${If} $R1 == "1"
 !insertmacro SelectSection ${OpenWith}
 ${EndIf}
 ReadRegStr $R1 HKCU "Software\IDEORIN\Unfolva" "IdentityOwner"
 StrCmp $R1 "" modern_done
 StrCmp $R1 $PreviousInstall 0 modern_done
 !insertmacro SelectSection ${ModernMenu}
 modern_done:
 ${GetOptions} $R0 "/MENU=" $R1
 ${If} $R1 == "1"
 !insertmacro SelectSection ${Menu}
 ${EndIf}
 ${If} $R1 == "0"
 !insertmacro UnselectSection ${Menu}
 ${EndIf}
 ${GetOptions} $R0 "/OPENWITH=" $R1
 ${If} $R1 == "1"
 !insertmacro SelectSection ${OpenWith}
 ${EndIf}
 ${If} $R1 == "0"
 !insertmacro UnselectSection ${OpenWith}
 ${EndIf}
 ${GetOptions} $R0 "/MODERN=" $R1
 ${If} $R1 == "1"
 !insertmacro SelectSection ${ModernMenu}
 ${EndIf}
 ${If} $R1 == "0"
 !insertmacro UnselectSection ${ModernMenu}
 ${EndIf}
 !if ${MODERN_MENU_AVAILABLE} == 0
 ; An unsigned identity must not be offered as an interactive selection.
 ; Silent /MODERN=1 remains an explicit request and fails at preflight.
 IfSilent modern_availability_done
 !insertmacro UnselectSection ${ModernMenu}
 !insertmacro SetSectionFlag ${ModernMenu} ${SF_RO}
 modern_availability_done:
 !endif
FunctionEnd

Function un.onInit
 CreateDirectory "E:\Codex\Temp"
 UnsafeStrCpy $TEMP "E:\Codex\Temp"
 SetRegView 64

 System::Call 'kernel32::SetEnvironmentVariableW(w "TEMP", w "E:\Codex\Temp")'
 System::Call 'kernel32::SetEnvironmentVariableW(w "TMP", w "E:\Codex\Temp")'
 StrCpy $PowerShellExe "$WINDIR\Sysnative\WindowsPowerShell\v1.0\powershell.exe"
 ReadRegStr $PreviousInstall HKCU "Software\IDEORIN\Unfolva" "InstallDir"
 CreateDirectory "E:\Codex\Temp"
 GetTempFileName $TempInstall "E:\Codex\Temp"
 Delete "$TempInstall"
 CreateDirectory "$TempInstall"
 StrCpy $ResultFile "$TempInstall\result.txt"
 CopyFiles /SILENT "$INSTDIR\InstallerSupport.ps1" "$TempInstall\InstallerSupport.ps1"
FunctionEnd

Section "Uninstall"
 ClearErrors
 Delete "$ResultFile"
 ClearErrors
 nsExec::Exec /TIMEOUT=60000 '"$PowerShellExe" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "$TempInstall\InstallerSupport.ps1" -Action PreflightRemove -InstallDirectory "$INSTDIR" -ResultFile "$ResultFile"'
 Pop $ResultCode
 IfErrors uninstall_failed
 StrCmp $ResultCode "0" 0 uninstall_failed
 Delete "$ResultFile"
 ClearErrors
 nsExec::Exec /TIMEOUT=60000 '"$PowerShellExe" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "$TempInstall\InstallerSupport.ps1" -Action RemoveIdentity -InstallDirectory "$INSTDIR" -ResultFile "$ResultFile"'
 Pop $ResultCode
 IfErrors uninstall_failed
 StrCmp $ResultCode "0" 0 uninstall_failed
 StrCpy $DeleteFailed "0"
 !include "${PACKAGE_WORK}\uninstall-files.nsh"
 StrCmp $DeleteFailed "0" 0 uninstall_failed
 Delete "$ResultFile"
 ClearErrors
 nsExec::Exec /TIMEOUT=60000 '"$PowerShellExe" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "$TempInstall\InstallerSupport.ps1" -Action Remove -InstallDirectory "$INSTDIR" -ResultFile "$ResultFile"'
 Pop $ResultCode
 IfErrors uninstall_failed
 StrCmp $ResultCode "0" 0 uninstall_failed
 ; InstallerSupport removes only shortcuts still targeting this installation.
 Delete "$INSTDIR\Uninstall.exe"
 RMDir "$INSTDIR"
 Delete "$TempInstall\InstallerSupport.ps1"
 Delete "$ResultFile"
 RMDir "$TempInstall"
 ClearErrors
 System::Call 'shell32::SHChangeNotify(i 0x08000000, i 0, p 0, p 0)'
 SetErrorLevel 0
 Goto uninstall_done
 uninstall_failed:
 StrCpy $ErrorMessage "卸载未完成。请关闭启匣及占用文件的程序后重试；未终止任何进程。"
 ClearErrors
 FileOpen $R0 "$ResultFile" r
 IfErrors uninstall_no_result
 FileReadUTF16LE $R0 $ErrorMessage
 FileClose $R0
 uninstall_no_result:
 StrCmp $ErrorMessage "OK" 0 +2
 StrCpy $ErrorMessage "卸载未完成；程序文件删除失败，请关闭占用文件的程序后重试。"
 MessageBox MB_OK|MB_ICONSTOP "$ErrorMessage$\r$\n详细结果：$ResultFile" /SD IDOK
 SetErrorLevel 1
 Abort
 uninstall_done:
SectionEnd

