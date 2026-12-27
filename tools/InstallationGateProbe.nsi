; This probe only opens handles. No payload, registry access, process scan
; or installer actions. The script stages it alongside disposable binaries.
Unicode True
SilentInstall silent
RequestExecutionLevel user
Name "SumaFile installation gate probe"
OutFile "${PROBE}"
!include "FileFunc.nsh"
!include "LogicLib.nsh"
!include "..\packaging\winui\InstallationGate.nsh"
!insertmacro DefineInstallationGate ""
Section
  StrCpy $INSTDIR "$EXEDIR"
  ${GetParameters} $R0
  !insertmacro ParseUpdateHandoff
  Call EnterMaintenance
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
