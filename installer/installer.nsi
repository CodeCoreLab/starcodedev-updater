Unicode true
!include "MUI2.nsh"
!include "FileFunc.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
!ifdef CONFIG_NSH
  !include "${CONFIG_NSH}"
!endif
!ifndef APP_ID
  !error "APP_ID required"
!endif
!ifndef APP_NAME
  !error "APP_NAME required"
!endif
!ifndef APP_VERSION
  !error "APP_VERSION required"
!endif
!ifndef PAYLOAD_DIR
  !error "PAYLOAD_DIR required"
!endif
!ifndef SETUP_NAME
  !define SETUP_NAME "${APP_ID}-${APP_VERSION}-setup"
!endif
!ifndef APP_ICON
  !define APP_ICON "StarCodeDevUpdater.exe"
!endif

; 安装器界面 Name 用 ASCII 安全名（APP_ID），快捷方式名/开始菜单/注册表 DisplayName 仍用 ${APP_NAME}
Name "${APP_ID}"
BrandingText "${APP_NAME} ${APP_VERSION}"
!ifdef OUT_FILE
  OutFile "${OUT_FILE}"
!else
  OutFile "${SETUP_NAME}.exe"
!endif
InstallDir "$LOCALAPPDATA\StarCodeDev\${APP_ID}"
InstallDirRegKey HKCU "Software\StarCodeDev\${APP_ID}" "InstallDir"
!ifdef REQUEST_EXEC_LEVEL
  RequestExecutionLevel ${REQUEST_EXEC_LEVEL}
!else
  RequestExecutionLevel user
!endif
ShowInstDetails show
AutoCloseWindow true
SetCompressor lzma
VIProductVersion "${APP_VERSION}.0"
VIAddVersionKey "ProductName" "${APP_NAME}"
VIAddVersionKey "ProductVersion" "${APP_VERSION}"
VIAddVersionKey "FileDescription" "${APP_NAME} Installer"
VIAddVersionKey "LegalCopyright" "StarCodeDev"
VIAddVersionKey "FileVersion" "${APP_VERSION}"

!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

; payload-manifest.txt 使用 LF 换行，逐行删除上一版装过的文件（不碰 data/ 等用户数据目录）。
!macro DeleteListedFiles
  ${If} ${FileExists} "$INSTDIR\payload-manifest.txt"
    FileOpen $0 "$INSTDIR\payload-manifest.txt" r
    ${Do}
      ClearErrors
      FileRead $0 $1
      ${If} ${Errors}
        ${ExitDo}
      ${EndIf}
      StrCpy $1 $1 -1
      ${If} $1 != ""
        Delete "$INSTDIR\$1"
      ${EndIf}
    ${Loop}
    FileClose $0
  ${EndIf}
!macroend

Section "Install"
  SetShellVarContext current
  !insertmacro DeleteListedFiles
  SetOutPath "$INSTDIR"
  SetOverwrite on
  File /r "${PAYLOAD_DIR}\*"
  ; 可选安装后钩子（如关闭上游自带更新器配置），执行完即删除，不留在安装目录。
  ${If} ${FileExists} "$INSTDIR\post-install.ps1"
    ExecWait '"$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File "$INSTDIR\post-install.ps1"'
    Delete "$INSTDIR\post-install.ps1"
  ${EndIf}
  WriteRegStr HKCU "Software\StarCodeDev\${APP_ID}" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "Software\StarCodeDev\${APP_ID}" "Version" "${APP_VERSION}"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_ID}" "DisplayName" "${APP_NAME}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_ID}" "DisplayVersion" "${APP_VERSION}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_ID}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_ID}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_ID}" "InstallLocation" "$INSTDIR"
  CreateDirectory "$SMPROGRAMS\StarCodeDev"
  !ifndef NO_SHORTCUTS
    CreateShortcut "$SMPROGRAMS\StarCodeDev\${APP_NAME}.lnk" "$INSTDIR\StarCodeDevUpdater.exe" "" "$INSTDIR\${APP_ICON}" 0
    CreateShortcut "$DESKTOP\${APP_NAME}.lnk" "$INSTDIR\StarCodeDevUpdater.exe" "" "$INSTDIR\${APP_ICON}" 0
  !endif
SectionEnd

Section "Uninstall"
  SetShellVarContext current
  !insertmacro DeleteListedFiles
  !ifndef NO_SHORTCUTS
    Delete "$SMPROGRAMS\StarCodeDev\${APP_NAME}.lnk"
    Delete "$DESKTOP\${APP_NAME}.lnk"
  !endif
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_ID}"
  DeleteRegKey HKCU "Software\StarCodeDev\${APP_ID}"
  Delete "$INSTDIR\Uninstall.exe"
  ; 用户数据目录（data/、配置文件等）与运行期产生的日志一律保留。
  RMDir "$INSTDIR"
SectionEnd
