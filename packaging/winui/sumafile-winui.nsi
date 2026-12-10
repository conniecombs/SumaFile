Unicode True
!include "MUI2.nsh"
!include "FileFunc.nsh"
!include "LogicLib.nsh"

!ifndef PAYLOAD
  !error "PAYLOAD must be defined (staged WinUI payload directory)."
!endif
!ifndef VERSION
  !error "VERSION must be defined."
!endif
!ifndef NUMERIC_VERSION
  !define NUMERIC_VERSION "1.2.0"
!endif
!ifndef OUTFILE
  !error "OUTFILE must be defined."
!endif
!ifndef ICON
  !define ICON "icon.ico"
!endif

Name "SumaFile"
OutFile "${OUTFILE}"
InstallDir "$LOCALAPPDATA\Programs\SumaFile-WinUI"
; A reinstall or upgrade without /D= goes to the folder the last install recorded below, so the user's plugins, plugin
; data, plugin-approvals.json and plugins.log in that folder are kept.
InstallDirRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI" "InstallLocation"
RequestExecutionLevel user
SetCompressor /SOLID lzma
Icon "${ICON}"
UninstallIcon "${ICON}"
BrandingText "SumaFile ${VERSION}"

!define MUI_ABORTWARNING
!define MUI_ICON "${ICON}"
!define MUI_UNICON "${ICON}"

!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

VIProductVersion "${NUMERIC_VERSION}.0"
VIAddVersionKey /LANG=1033 "ProductName" "SumaFile"
VIAddVersionKey /LANG=1033 "FileDescription" "SumaFile WinUI host"
VIAddVersionKey /LANG=1033 "FileVersion" "${VERSION}"
VIAddVersionKey /LANG=1033 "ProductVersion" "${VERSION}"
VIAddVersionKey /LANG=1033 "CompanyName" "SumaFile Team"
VIAddVersionKey /LANG=1033 "LegalCopyright" "SumaFile Team"

; Deletes a shortcut, trying for five seconds. A shortcut the shell or a virus scanner still has open cannot be
; deleted, and Delete says nothing: it stayed on the desktop, pointing at a folder that is gone.
!macro DeleteShortcut PATH
  StrCpy $1 0
  ${Do}
    Delete "${PATH}"
    ${IfNot} ${FileExists} "${PATH}"
      ${ExitDo}
    ${EndIf}
    IntOp $1 $1 + 1
    ${If} $1 >= 10
      ${ExitDo}
    ${EndIf}
    Sleep 500
  ${Loop}
!macroend

Section "Install"
  ; The uninstaller removes $INSTDIR whole, with the user's plugins and their data in it. That is only right for a
  ; folder that is SumaFile's alone, so SumaFile is never installed into a folder that already holds files and is
  ; not an install of SumaFile: a folder typed on the directory page or given with /D= can be the user's own.
  ${DirState} "$INSTDIR" $0
  ${If} $0 == 1
  ${AndIfNot} ${FileExists} "$INSTDIR\SumaFile.exe"
  ${AndIfNot} ${FileExists} "$INSTDIR\SimpleFile.exe"
    MessageBox MB_OK|MB_ICONSTOP "$INSTDIR already holds files that are not SumaFile's.$\r$\n$\r$\nSumaFile needs a folder of its own: uninstalling it removes the whole folder. Choose an empty folder, or a new one." /SD IDOK
    SetErrorLevel 2
    Abort "SumaFile was not installed: $INSTDIR holds other files."
  ${EndIf}

  ; Ended here, once the install has begun, and not when the setup opens: a user who only looks at the setup and
  ; closes it loses no running copy, and no transfer in it.
  nsExec::ExecToLog 'taskkill /F /IM SumaFile.exe'
  nsExec::ExecToLog 'taskkill /F /IM SimpleFile.exe'
  nsExec::ExecToLog 'taskkill /F /IM SimpleFile.App.exe'
  nsExec::ExecToLog 'taskkill /F /IM simplefile-service.exe'
  ; The service's media and video processes. They end with the service; this is for one that outlived it.
  nsExec::ExecToLog 'taskkill /F /IM sumafile-media.exe'
  nsExec::ExecToLog 'taskkill /F /IM sumafile-video.exe'
  nsExec::ExecToLog 'taskkill /F /IM simplefile.exe'
  ; The bundled 7-Zip plugin's backend. Never kill 7za.exe: it could be the user's own job.
  nsExec::ExecToLog 'taskkill /F /IM sumafile-sevenzip-backend.exe'
  ; The bundled FTP/SFTP plugin's backend. Its profiles live in $INSTDIR\plugins-data\com.sumafile.remote, which a
  ; reinstall keeps, and its saved passwords in Windows Credential Manager.
  nsExec::ExecToLog 'taskkill /F /IM sumafile-remote-backend.exe'
  ; The bundled Git plugin's backend. Never kill git.exe: it could be the user's own.
  nsExec::ExecToLog 'taskkill /F /IM sumafile-git-backend.exe'
  Pop $0

  ; 1.0.4 shipped 7-Zip in tools\7zip; it now ships as the bundled plugin. Replace each bundled plugin folder
  ; whole so no file from an older plugin stays behind. Only those folders: the user's plugins in $INSTDIR\plugins,
  ; $INSTDIR\plugins-data, plugin-approvals.json and plugins.log are the app's own files and survive a reinstall or
  ; upgrade. Uninstall removes them with the rest of $INSTDIR.
  RMDir /r "$INSTDIR\tools\7zip"
  RMDir "$INSTDIR\tools"
  RMDir /r "$INSTDIR\plugins\com.sumafile.sevenzip"
  RMDir /r "$INSTDIR\plugins\com.sumafile.remote"
  RMDir /r "$INSTDIR\plugins\com.sumafile.git"

  SetOutPath "$INSTDIR"
  File /r "${PAYLOAD}\*.*"

  CreateDirectory "$SMPROGRAMS"
  Delete "$SMPROGRAMS\SimpleFile (WinUI).lnk"
  Delete "$DESKTOP\SimpleFile (WinUI).lnk"
  CreateShortCut "$SMPROGRAMS\SumaFile.lnk" "$INSTDIR\SumaFile.exe" "" "$INSTDIR\SumaFile.exe" 0
  CreateShortCut "$DESKTOP\SumaFile.lnk" "$INSTDIR\SumaFile.exe" "" "$INSTDIR\SumaFile.exe" 0

  WriteUninstaller "$INSTDIR\uninstall.exe"

  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI" "DisplayName" "SumaFile"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI" "Publisher" "SumaFile Team"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI" "DisplayIcon" "$INSTDIR\SumaFile.exe"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI" "UninstallString" "$\"$INSTDIR\uninstall.exe$\""
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI" "QuietUninstallString" "$\"$INSTDIR\uninstall.exe$\" /S"
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI" "NoModify" 1
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI" "NoRepair" 1

  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI" "EstimatedSize" "$0"
SectionEnd

Section "Uninstall"
  nsExec::ExecToLog 'taskkill /F /IM SumaFile.exe'
  nsExec::ExecToLog 'taskkill /F /IM SimpleFile.exe'
  nsExec::ExecToLog 'taskkill /F /IM simplefile-service.exe'
  nsExec::ExecToLog 'taskkill /F /IM sumafile-media.exe'
  nsExec::ExecToLog 'taskkill /F /IM sumafile-video.exe'
  nsExec::ExecToLog 'taskkill /F /IM sumafile-sevenzip-backend.exe'
  nsExec::ExecToLog 'taskkill /F /IM sumafile-remote-backend.exe'
  ; Never git.exe, as in .onInit.
  nsExec::ExecToLog 'taskkill /F /IM sumafile-git-backend.exe'
  Pop $0

  !insertmacro DeleteShortcut "$SMPROGRAMS\SumaFile.lnk"
  !insertmacro DeleteShortcut "$DESKTOP\SumaFile.lnk"
  Delete "$SMPROGRAMS\SimpleFile (WinUI).lnk"
  Delete "$DESKTOP\SimpleFile (WinUI).lnk"
  Delete "$INSTDIR\uninstall.exe"
  RMDir /r "$INSTDIR"
  ; A user plugin's backend can still be exiting after SumaFile's kill-on-close job closed, with its exe or a file in
  ; plugins-data open: try once more after it has had time to go.
  ${If} ${FileExists} "$INSTDIR\*.*"
    Sleep 1500
    RMDir /r "$INSTDIR"
  ${EndIf}
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI"
SectionEnd
