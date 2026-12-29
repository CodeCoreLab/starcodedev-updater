Unicode true
!include "MUI2.nsh"
!include "FileFunc.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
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

Name "${APP_NAME}"
OutFile "${SETUP_NAME}.exe"
InstallDir "$LOCALAPPDATA\StarCodeDev\${APP_ID}"
InstallDirRegKey HKCU "Software\StarCodeDev\${APP_ID}" "InstallDir"
RequestExecutionLevel user
ShowInstDetails show
AutoCloseWindow true
SetCompressor /SOLID lzma
VIProductVersion "1.0.0.0"
VIAddVersionKey "ProductName" "${APP_NAME}"
VIAddVersionKey "ProductVersion" "${APP_VERSION}"
VIAddVersionKey "FileDescription" "${APP_NAME} Installer"
VIAddVersionKey "LegalCopyright" "StarCodeDev"
VIAddVersionKey "FileVersion" "${APP_VERSION}"

!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

Section "Install"
  SetShellVarContext current
  SetOutPath "$INSTDIR"
  SetOverwrite on
  File /r "${PAYLOAD_DIR}\*"
  WriteRegStr HKCU "Software\StarCodeDev\${APP_ID}" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "Software\StarCodeDev\${APP_ID}" "Version" "${APP_VERSION}"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_ID}" "DisplayName" "${APP_NAME}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_ID}" "DisplayVersion" "${APP_VERSION}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_ID}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_ID}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_ID}" "InstallLocation" "$INSTDIR"
  CreateDirectory "$SMPROGRAMS\StarCodeDev"
  CreateShortcut "$SMPROGRAMS\StarCodeDev\${APP_NAME}.lnk" "$INSTDIR\StarCodeDevUpdater.exe" "" "$INSTDIR\StarCodeDevUpdater.exe" 0
SectionEnd

Section "Uninstall"
  SetShellVarContext current
  Delete "$SMPROGRAMS\StarCodeDev\${APP_NAME}.lnk"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_ID}"
  DeleteRegKey HKCU "Software\StarCodeDev\${APP_ID}"
  Delete "$INSTDIR\StarCodeDevUpdater.exe"
  Delete "$INSTDIR\update.json"
  Delete "$INSTDIR\Uninstall.exe"
  ; User data directories (including data/) are intentionally preserved.
  RMDir "$INSTDIR"
SectionEnd
