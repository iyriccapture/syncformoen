; 連動軟體 安裝檔（只裝給目前這個 Windows 帳號，不需要系統管理員權限）
; 用法：makensis -DVERSION=0.1.0 -DEXE=path\to\SyncForMoen.exe -DOUT=SyncForMoen-Setup.exe SyncForMoen.nsi
Unicode true
!include "MUI2.nsh"

!ifndef VERSION
  !define VERSION "0.1.0"
!endif
!ifndef EXE
  !define EXE "..\publish\SyncForMoen.exe"
!endif
!ifndef OUT
  !define OUT "SyncForMoen-Setup.exe"
!endif

!define APPNAME "連動軟體"
!define UNINSTKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\SyncForMoen"

Name "${APPNAME}"
OutFile "${OUT}"
InstallDir "$LOCALAPPDATA\Programs\SyncForMoen"
RequestExecutionLevel user
SetCompressor /SOLID lzma
Icon "..\src\SyncForMoen.App\Assets\icon.ico"
UninstallIcon "..\src\SyncForMoen.App\Assets\icon.ico"
VIProductVersion "${VERSION}.0"
VIAddVersionKey /LANG=1028 "ProductName" "${APPNAME}"
VIAddVersionKey /LANG=1028 "FileDescription" "${APPNAME} 安裝程式"
VIAddVersionKey /LANG=1028 "FileVersion" "${VERSION}"
VIAddVersionKey /LANG=1028 "ProductVersion" "${VERSION}"
VIAddVersionKey /LANG=1028 "LegalCopyright" "${APPNAME}"

!define MUI_ICON "..\src\SyncForMoen.App\Assets\icon.ico"
!define MUI_UNICON "..\src\SyncForMoen.App\Assets\icon.ico"
!define MUI_FINISHPAGE_RUN "$INSTDIR\SyncForMoen.exe"
!define MUI_FINISHPAGE_RUN_TEXT "現在開啟連動軟體"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "TradChinese"

; 更新時先關掉正在執行的那份，否則 exe 會被鎖住。設定和紀錄都在 %LOCALAPPDATA%\SyncForMoen，不受影響。
!macro StopApp
  nsExec::Exec 'taskkill /IM SyncForMoen.exe /F'
  Pop $0
  Sleep 1000
!macroend

Section "Install"
  !insertmacro StopApp
  SetOutPath "$INSTDIR"
  File "${EXE}"
  WriteUninstaller "$INSTDIR\Uninstall.exe"

  CreateShortcut "$SMPROGRAMS\${APPNAME}.lnk" "$INSTDIR\SyncForMoen.exe"
  CreateShortcut "$DESKTOP\${APPNAME}.lnk" "$INSTDIR\SyncForMoen.exe"

  WriteRegStr HKCU "${UNINSTKEY}" "DisplayName" "${APPNAME}"
  WriteRegStr HKCU "${UNINSTKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINSTKEY}" "Publisher" "${APPNAME}"
  WriteRegStr HKCU "${UNINSTKEY}" "DisplayIcon" "$INSTDIR\SyncForMoen.exe"
  WriteRegStr HKCU "${UNINSTKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINSTKEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${UNINSTKEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTKEY}" "NoRepair" 1
SectionEnd

Section "Uninstall"
  !insertmacro StopApp
  Delete "$INSTDIR\SyncForMoen.exe"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  Delete "$SMPROGRAMS\${APPNAME}.lnk"
  Delete "$DESKTOP\${APPNAME}.lnk"
  ; 開機自動啟動、Cent 原生主機登記一併移除；設定與紀錄（%LOCALAPPDATA%\SyncForMoen）保留，重裝後可直接用。
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "SyncForMoen"
  DeleteRegKey HKCU "Software\Google\Chrome\NativeMessagingHosts\tw.syncformoen.roster"
  DeleteRegKey HKCU "Software\Chromium\NativeMessagingHosts\tw.syncformoen.roster"
  DeleteRegKey HKCU "${UNINSTKEY}"
SectionEnd
