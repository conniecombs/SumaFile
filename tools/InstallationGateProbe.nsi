; This probe only opens handles and checks a disposable profile. No
; registration, process scan or installation.
Unicode True
SilentInstall silent
RequestExecutionLevel user
Name "SumaFile installation gate probe"
OutFile "${PROBE}"
!ifdef SETUP_INVENTORY
  ; The signed probe runs the actual reader trial. It never calls the
  ; source registration check, legacy stop or install section.
  !include "..\packaging\winui\SetupHost.nsh"
!endif
!include "FileFunc.nsh"
!include "LogicLib.nsh"
!include "..\packaging\winui\InstallationGate.nsh"
!include "..\packaging\winui\UpdateHandoff.nsh"
!include "..\packaging\winui\UpdateCheckpoint.nsh"
!insertmacro DefineInstallationGate ""
Section
  StrCpy $INSTDIR "$EXEDIR"
  ${GetParameters} $R0
  !insertmacro ParseUpdateHandoff
  Call EnterMaintenance
  !insertmacro VerifyUpdateCheckpoint "${CHECK_SERVICE}"
  ReadEnvStr $3 "SUMAFILE_PROBE_EVENTS"
  StrCmp $3 "" complete
  System::Call 'kernel32::OpenEventW(i 2, i 0, w "$3.ready") p.r0'
  System::Call 'kernel32::OpenEventW(i 0x100000, i 0, w "$3.stop") p.r1'
  System::Call 'kernel32::SetEvent(p r0) i.r2'
  StrCmp $2 0 failed
  System::Call 'kernel32::WaitForSingleObject(p r1, i 15000) i.r2'
  StrCmp $2 0 complete
  failed:
    SetErrorLevel 5
    Quit
  complete:
  !insertmacro ReleaseInstallationDirectory
  !insertmacro ReleaseInstallationGate
SectionEnd
