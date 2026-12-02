!include "MUI2.nsh"

Name "Hydra Cloud"
OutFile "..\dist-native\Hydra-Cloud-Setup-2.0.0.exe"
InstallDir "$LOCALAPPDATA\Programs\Hydra Cloud"
InstallDirRegKey HKCU "Software\HydraCloud" "InstallDir"
RequestExecutionLevel user
SetCompressor /SOLID lzma

!define MUI_ICON "..\assets\icon.ico"
!define MUI_UNICON "..\assets\icon.ico"
!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN "$INSTDIR\HydraCloud.exe"
!define MUI_FINISHPAGE_RUN_TEXT "Launch Hydra Cloud"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"

Section "Install"
  ; Close any running instance cleanly before overwriting files
  nsExec::ExecToStack 'taskkill /F /IM HydraCloud.exe'
  Sleep 500

  SetOutPath "$INSTDIR"
  File /r "..\dist-native\stage\*.*"

  WriteRegStr HKCU "Software\HydraCloud" "InstallDir" "$INSTDIR"
  WriteUninstaller "$INSTDIR\Uninstall Hydra Cloud.exe"

  ; Register in Windows Installed Apps (Add/Remove Programs)
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\HydraCloud" "DisplayName" "Hydra Cloud"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\HydraCloud" "DisplayVersion" "2.0.0"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\HydraCloud" "Publisher" "SirEthic"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\HydraCloud" "DisplayIcon" "$INSTDIR\assets\icon.ico"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\HydraCloud" "UninstallString" '"$INSTDIR\Uninstall Hydra Cloud.exe"'
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\HydraCloud" "NoModify" 1
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\HydraCloud" "NoRepair" 1

  ; Shortcuts
  CreateShortCut "$SMPROGRAMS\Hydra Cloud.lnk" "$INSTDIR\HydraCloud.exe" "" "$INSTDIR\assets\icon.ico" 0
  CreateShortCut "$DESKTOP\Hydra Cloud.lnk" "$INSTDIR\HydraCloud.exe" "" "$INSTDIR\assets\icon.ico" 0
SectionEnd

Section "Uninstall"
  nsExec::ExecToStack 'taskkill /F /IM HydraCloud.exe'
  Sleep 500

  Delete "$SMPROGRAMS\Hydra Cloud.lnk"
  Delete "$DESKTOP\Hydra Cloud.lnk"
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "HydraCloud"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\HydraCloud"
  DeleteRegKey HKCU "Software\HydraCloud"

  RMDir /r "$INSTDIR"
SectionEnd
