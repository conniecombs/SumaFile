Unicode True
!include "MUI2.nsh"
!include "FileFunc.nsh"
!include "LogicLib.nsh"
!include "Sections.nsh"
!include "InstalledProcesses.nsh"
!include "InstallationGate.nsh"
!include "RegistrationGate.nsh"
!include "UpdateHandoff.nsh"
!include "SetupHost.nsh"
!include "UpdateCheckpoint.nsh"
!include "UpdateAdmission.nsh"
!include "SetupOwnership.nsh"

!ifndef PAYLOAD
  !error "PAYLOAD must be defined (staged WinUI payload directory)."
!endif
!ifndef SETUP_PLUGINS
  !error "SETUP_PLUGINS must be defined (verified marketplace contents)."
!endif
!ifndef VERSION
  !error "VERSION must be defined."
!endif
!ifndef NUMERIC_VERSION
  !define NUMERIC_VERSION "0.8.6"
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

!define MUI_PAGE_HEADER_TEXT "Choose plugins"
!define MUI_PAGE_HEADER_SUBTEXT "Select the tools you want to use in SumaFile."
!define MUI_COMPONENTSPAGE_TEXT_TOP "Choose any combination of plugins. Run setup again to change your selection. Your saved plugin data is kept."
!insertmacro MUI_PAGE_COMPONENTS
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

Var WasRunning
!ifdef SETUP_INVENTORY
  Var UpdateContinuity
  Var UpdateActivation
!endif
!define PluginKey "Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI"
!define MsiKey "Software\SumaFile\WinUI"
!define SetupRegistration "Global\SumaFile.Setup.v1"
!insertmacro DefineSetupOwnership ""
!insertmacro DefineSetupOwnership "un."
!insertmacro DefineInstallationGate ""
!insertmacro DefineInstallationGate "un."
!insertmacro DefineStopInstalledProcesses ""
!insertmacro DefineStopInstalledProcesses "un."
!insertmacro DefineProcessScan "WaitForInstalledProcesses" "wait"

; Release maintenance before relaunch. An in-app handoff exits voluntarily,
; so the process scan alone cannot tell us whether the user expects a restart.
Function .onInstSuccess
  !insertmacro ReleaseInstallationDirectory
  !insertmacro ReleaseInstallationGate
  ${If} $UpdateCheckpoint != ""
    !insertmacro ActivateCheckedSetup
    Return
  ${EndIf}
  StrCmp $UpdateRequested 1 0 +2
  StrCpy $WasRunning 1
  ${If} ${Silent}
  ${AndIf} $WasRunning == "1"
  ${AndIf} ${FileExists} "$INSTDIR\SumaFile.exe"
    Exec '"$INSTDIR\SumaFile.exe"'
  ${EndIf}
FunctionEnd

Section "SumaFile (required)" CoreSection
  SectionIn RO
  ; The uninstaller removes $INSTDIR whole, with the user's plugins and their data in it. That is only right for a
  ; folder that is SumaFile's alone, so SumaFile is never installed into a folder that already holds files and is
  ; not an install of SumaFile: a folder typed on the directory page or given with /D= can be the user's own.
  Call SetupOwnership
  ${If} $0 == "registered"
    Call EnterMaintenance
    Call SetupOwnership
    StrCmp $0 "registered" 0 foreign
    ${If} $UpdateCheckpoint != ""
      ; A checked update can only wait for a voluntary exit. Do not grant
      ; termination rights even if a supervisor file disappeared.
      Call WaitForInstalledProcesses
      !insertmacro VerifyUpdateCheckpoint "${PAYLOAD}\simplefile-service.exe"
      !insertmacro VerifyUpdateSource
      Call RequireUpdateChoices
    ${Else}
      Call StopInstalledProcesses
    ${EndIf}
    ; Another setup may have changed ownership while this one waited.
    Call SetupOwnership
    StrCmp $0 "registered" 0 foreign
    !insertmacro BeginUpdateAdmission
  ${ElseIf} $0 == "fresh"
    StrCmp $UpdateRequested 1 foreign
    CreateDirectory "$INSTDIR"
    Call EnterMaintenance
    Call SetupOwnership
    StrCmp $0 "fresh" 0 foreign
  ${Else}
    foreign:
    MessageBox MB_OK|MB_ICONSTOP "Use the registered SumaFile setup folder. For a first install, choose an empty local folder. Uninstalling removes the entire installation folder." /SD IDOK
    SetErrorLevel 2
    Abort "SumaFile could not verify the installation folder."
  ${EndIf}

  ; 1.0.4 shipped 7-Zip in tools\7zip; it now ships as the bundled plugin. Replace each bundled plugin folder
  ; whole so no file from an older plugin stays behind. Only those folders: the user's plugins in $INSTDIR\plugins,
  ; $INSTDIR\plugins-data, plugin-approvals.json and plugins.log are the app's own files and survive a reinstall or
  ; upgrade. Uninstall removes them with the rest of $INSTDIR.
  RMDir /r "$INSTDIR\tools\7zip"
  RMDir "$INSTDIR\tools"
  RMDir /r "$INSTDIR\plugins\com.sumafile.sevenzip"
  RMDir /r "$INSTDIR\plugins\com.sumafile.remote"
  RMDir /r "$INSTDIR\plugins\com.sumafile.git"
  RMDir /r "$INSTDIR\plugins\.sumafile-setup\com.sumafile.textinspector"
  RMDir /r "$INSTDIR\plugins\.sumafile-setup\com.sumafile.filemix"
  RMDir /r "$INSTDIR\plugins\.sumafile-setup\com.sumafile.intelligentautotagger"

  !insertmacro ExtractSetupHost "$INSTDIR"
SectionEnd

Section "7-Zip archives" SevenZip
  SetOutPath "$INSTDIR\plugins\com.sumafile.sevenzip"
  File /r "${PAYLOAD}\plugins\com.sumafile.sevenzip\*.*"
SectionEnd

Section "Remote connections (FTP, FTPS, SFTP)" Remote
  SetOutPath "$INSTDIR\plugins\com.sumafile.remote"
  File /r "${PAYLOAD}\plugins\com.sumafile.remote\*.*"
SectionEnd

Section "Git integration" Git
  SetOutPath "$INSTDIR\plugins\com.sumafile.git"
  File /r "${PAYLOAD}\plugins\com.sumafile.git\*.*"
SectionEnd

Section /o "Text Inspector" TextInspector
  SetOutPath "$INSTDIR\plugins\.sumafile-setup\com.sumafile.textinspector"
  File /r "${SETUP_PLUGINS}\com.sumafile.textinspector\*.*"
SectionEnd

Section /o "File Mix" FileMix
  SetOutPath "$INSTDIR\plugins\.sumafile-setup\com.sumafile.filemix"
  File /r "${SETUP_PLUGINS}\com.sumafile.filemix\*.*"
SectionEnd

Section /o "Intelligent Auto-Tagger" IntelligentAutoTagger
  SetOutPath "$INSTDIR\plugins\.sumafile-setup\com.sumafile.intelligentautotagger"
  File /r "${SETUP_PLUGINS}\com.sumafile.intelligentautotagger\*.*"
SectionEnd

; On a silent update, restore what the user installed. An explicit switch
; overrides just that component, e.g. /Git=0 /TextInspector=1.
!macro LoadPlugin NAME
  StrCpy $R2 ""
  ${If} $R1 == $INSTDIR
    ReadRegDWORD $R2 HKCU "${PluginKey}" "Plugin${NAME}"
  ${EndIf}
  ClearErrors
  ${GetOptions} $R0 "/${NAME}=" $R3
  ${IfNot} ${Errors}
    ${If} $R3 != "0"
    ${AndIf} $R3 != "1"
      MessageBox MB_OK|MB_ICONSTOP "Use /${NAME}=1 to include the plugin or /${NAME}=0 to leave it out." /SD IDOK
      SetErrorLevel 4
      Abort
    ${EndIf}
    StrCpy $R2 $R3
  ${EndIf}
  ${If} $R2 == "1"
    !insertmacro SelectSection ${${NAME}}
  ${ElseIf} $R2 == "0"
    !insertmacro UnselectSection ${${NAME}}
  ${EndIf}
!macroend

Function .onInit
  ${GetParameters} $R0
  !insertmacro ParseUpdateHandoff
  !insertmacro ReserveSetupRegistration
  ReadRegStr $R1 HKCU "${PluginKey}" "InstallLocation"
  !insertmacro LoadPlugin SevenZip
  !insertmacro LoadPlugin Remote
  !insertmacro LoadPlugin Git
  !insertmacro LoadPlugin TextInspector
  !insertmacro LoadPlugin FileMix
  !insertmacro LoadPlugin IntelligentAutoTagger
  ClearErrors
FunctionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${CoreSection} "The SumaFile dual-pane file manager and file service."
  !insertmacro MUI_DESCRIPTION_TEXT ${SevenZip} "Open and extract 7-Zip archives. ZIP support is built in."
  !insertmacro MUI_DESCRIPTION_TEXT ${Remote} "Browse and transfer files over FTP, FTPS and SFTP."
  !insertmacro MUI_DESCRIPTION_TEXT ${Git} "Show repository status and Git commands. Requires Git for Windows."
  !insertmacro MUI_DESCRIPTION_TEXT ${TextInspector} "Inspect encoding, line endings, line counts and trailing whitespace."
  !insertmacro MUI_DESCRIPTION_TEXT ${FileMix} "Summarize a selection or folder by file extension and size."
  !insertmacro MUI_DESCRIPTION_TEXT ${IntelligentAutoTagger} "Suggest image tags locally. Requires a separate SigLIP 2 model pack."
!insertmacro MUI_FUNCTION_DESCRIPTION_END

!macro SavePlugin NAME
  SectionGetFlags ${${NAME}} $0
  IntOp $0 $0 & ${SF_SELECTED}
  ClearErrors
  WriteRegDWORD HKCU "${PluginKey}" "Plugin${NAME}" $0
  IfErrors registrationFailed
!macroend

; A checked update has no component switches. A missing or changed choice
; cannot silently select defaults or remove a component during maintenance.
!macro RequirePlugin NAME
  ClearErrors
  ReadRegDWORD $R2 HKCU "${PluginKey}" "Plugin${NAME}"
  IfErrors changed
  SectionGetFlags ${${NAME}} $0
  IntOp $0 $0 & ${SF_SELECTED}
  StrCmpS $R2 $0 0 changed
!macroend

Function UpdateChoicesMatch
  !insertmacro RequirePlugin SevenZip
  !insertmacro RequirePlugin Remote
  !insertmacro RequirePlugin Git
  !insertmacro RequirePlugin TextInspector
  !insertmacro RequirePlugin FileMix
  !insertmacro RequirePlugin IntelligentAutoTagger
  StrCpy $0 1
  Return
  changed:
    StrCpy $0 0
FunctionEnd

Function RequireUpdateChoices
  Call UpdateChoicesMatch
  ${If} $0 != 1
    SetErrorLevel 7
    Abort "Installed components changed. Review the installation before updating."
  ${EndIf}
FunctionEnd

; Only publish the new version after the required values round-trip exactly.
; A failed write must not reach .onInstSuccess and relaunch the desktop.
!macro SaveSetupString NAME VALUE
  ClearErrors
  WriteRegStr HKCU "${PluginKey}" "${NAME}" "${VALUE}"
  IfErrors registrationFailed
  ReadRegStr $0 HKCU "${PluginKey}" "${NAME}"
  IfErrors registrationFailed
  StrCmpS $0 "${VALUE}" 0 registrationFailed
!macroend

Section -Register
  !insertmacro VerifyUpdateTarget
  SetOutPath "$INSTDIR"
  !insertmacro SavePlugin SevenZip
  !insertmacro SavePlugin Remote
  !insertmacro SavePlugin Git
  !insertmacro SavePlugin TextInspector
  !insertmacro SavePlugin FileMix
  !insertmacro SavePlugin IntelligentAutoTagger

  Call UpdateChoicesMatch
  StrCmp $0 "1" 0 registrationFailed

  ; The extracted package and installed ownership check both require
  ; uninstall.exe at the root. Do not publish a version on write failure.
  ClearErrors
  WriteUninstaller "$INSTDIR\uninstall.exe"
  IfErrors registrationFailed

  !insertmacro SaveSetupString DisplayName "SumaFile"
  !insertmacro SaveSetupString Publisher "SumaFile Team"
  !insertmacro SaveSetupString InstallLocation "$INSTDIR"
  !insertmacro SaveSetupString DisplayIcon "$INSTDIR\SumaFile.exe"
  !insertmacro SaveSetupString UninstallString "$\"$INSTDIR\uninstall.exe$\""
  !insertmacro SaveSetupString QuietUninstallString "$\"$INSTDIR\uninstall.exe$\" /S"
  WriteRegDWORD HKCU "${PluginKey}" "NoModify" 1
  IfErrors registrationFailed
  WriteRegDWORD HKCU "${PluginKey}" "NoRepair" 1
  IfErrors registrationFailed

  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  ClearErrors
  WriteRegDWORD HKCU "${PluginKey}" "EstimatedSize" "$0"
  IfErrors registrationFailed
  Call SetupOwnership
  StrCmp $0 "registered" 0 registrationFailed
  !insertmacro SaveSetupString DisplayVersion "${VERSION}"
  !insertmacro FinishUpdateAdmission

  ; A checked upgrade keeps the executable at the same path. Preserve
  ; removed or customized shortcuts, including redirected desktop folders.
  ${If} $UpdateCheckpoint == ""
    CreateDirectory "$SMPROGRAMS"
    Delete "$SMPROGRAMS\SimpleFile (WinUI).lnk"
    Delete "$DESKTOP\SimpleFile (WinUI).lnk"
    CreateShortCut "$SMPROGRAMS\SumaFile.lnk" "$INSTDIR\SumaFile.exe" "" "$INSTDIR\SumaFile.exe" 0
    CreateShortCut "$DESKTOP\SumaFile.lnk" "$INSTDIR\SumaFile.exe" "" "$INSTDIR\SumaFile.exe" 0
  ${EndIf}
  Goto registered
  registrationFailed:
    SetErrorLevel 9
    Abort "SumaFile could not finish registering the installation. Run Setup again to repair it before starting SumaFile."
  registered:
SectionEnd

Section "Uninstall"
  !insertmacro ReserveSetupRegistration
  Call un.SetupOwnership
  ${If} $0 == "registered"
    Call un.EnterMaintenance
    Call un.SetupOwnership
    StrCmp $0 "registered" 0 invalid
    Call un.StopInstalledProcesses
    Call un.SetupOwnership
  ${EndIf}
  ${If} $0 != "registered"
    invalid:
    MessageBox MB_OK|MB_ICONSTOP "This folder is not the registered SumaFile installation. No files were removed." /SD IDOK
    SetErrorLevel 2
    Abort "Unrecognized installation folder."
  ${EndIf}
  !insertmacro DeleteShortcut "$SMPROGRAMS\SumaFile.lnk"
  !insertmacro DeleteShortcut "$DESKTOP\SumaFile.lnk"
  Delete "$SMPROGRAMS\SimpleFile (WinUI).lnk"
  Delete "$DESKTOP\SimpleFile (WinUI).lnk"
  Delete "$INSTDIR\uninstall.exe"
  !insertmacro ReleaseInstallationDirectory
  RMDir /r "$INSTDIR"
  ; A user plugin's backend can still be exiting after SumaFile's kill-on-close job closed, with its exe or a file in
  ; plugins-data open: try once more after it has had time to go.
  ${If} ${FileExists} "$INSTDIR\*.*"
    Sleep 1500
    RMDir /r "$INSTDIR"
  ${EndIf}
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI"
  !insertmacro ReleaseInstallationGate
SectionEnd
