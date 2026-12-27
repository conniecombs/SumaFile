; Disposable test adapter. Never part of the release setup.
Unicode True
Name "SumaFile bridge pilot"
OutFile "${OUTFILE}"
RequestExecutionLevel user
SilentInstall silent
AutoCloseWindow true
!include "FileFunc.nsh"
!include "..\..\packaging\winui\InstalledProcesses.nsh"
!include "..\..\packaging\winui\InstallationGate.nsh"
!insertmacro DefineInstallationGate ""

; Signal only the test that supplied this nonce, after matching the exact
; image and before waiting on its handle. The scan owns all its registers.
!macro OnBridgeOwnerWaiting
  Push $R0
  Push $R1
  ReadEnvStr $R0 "SUMAFILE_BRIDGE_WAIT_PROBE"
  StrLen $R1 $R0
  StrCmp $R1 32 0 noProbe
  System::Call 'shlwapi::StrSpnW(w R0, w "0123456789abcdef") i.R1'
  StrCmp $R1 32 0 noProbe
  System::Call 'kernel32::OpenEventW(i 2, i 0, w "Local\SumaFile.Bridge.Waiting.$R0") p.R1'
  StrCmp $R1 0 noProbe
  System::Call 'kernel32::SetEvent(p R1)'
  System::Call 'kernel32::CloseHandle(p R1)'
  noProbe:
  Pop $R1
  Pop $R0
!macroend

!insertmacro DefineProcessScan "WaitForInstalledProcesses" "wait"

Section
  ; The process token must agree with the supervisor and trial.
  System::Call 'kernel32::GetCurrentProcess() p.r0'
  System::Call 'advapi32::OpenProcessToken(p r0, i 8, *p .r1) i.r2'
  StrCmp $2 1 0 refuse
  System::Call 'advapi32::GetTokenInformation(p r1, i 20, *i .r2, i 4, *i .r3) i.r4'
  System::Call 'kernel32::CloseHandle(p r1)'
  StrCmp $4 1 0 refuse
  StrCmp $3 4 0 refuse
  StrCmp $2 0 0 refuse

  ; NSIS removes /D= from $CMDLINE. Check the complete native command line
  ; before passing the parsed destination as a single, quoted argument.
  System::Call 'kernel32::GetCommandLineW() p.r0'
  System::Call 'kernel32::lstrlenW(p r0) i.r1'
  IntCmp $1 ${NSIS_MAX_STRLEN} refuse 0 refuse
  System::Call 'kernel32::GetCommandLineW() w.r0'
  StrCmpS $0 '"$EXEPATH" /S /D=$INSTDIR' validate
  StrCmpS $0 '$EXEPATH /S /D=$INSTDIR' 0 refuse
  validate:
  ClearErrors
  ReadEnvStr $0 "SUMAFILE_ENGINE_TEST_ROOT"
  ReadEnvStr $1 "SUMAFILE_BRIDGE_TEST_ROOT"
  IfErrors refuse
  StrCmpS $0 $EXEDIR 0 refuse
  StrCmpS $1 $INSTDIR 0 refuse
  GetFullPathName $2 "$INSTDIR"
  StrCmpS $2 $INSTDIR 0 refuse
  ${GetParent} "$INSTDIR" $2
  StrCmpS "$2\Custom SumaFile" "$INSTDIR" 0 refuse
  ${GetParent} "$2" $3
  StrCmpS $3 $TEMP 0 refuse
  StrCpy $4 "$TEMP\sf-managed-"
  StrLen $5 $4
  StrCpy $6 $2 $5
  StrCmpS $6 $4 0 refuse
  StrCmpS $2 $4 refuse
  ; No malformed leaf, embedded quote, stream, missing or redirected folder.
  StrCpy $6 $2 "" $5
  leaf:
    StrCpy $7 $6 1
    StrCmp $7 "" directories
    StrCmp $7 '"' refuse
    StrCmp $7 ":" refuse
    StrCmp $7 "/" refuse
    StrCmp $7 "\" refuse
    StrCpy $6 $6 "" 1
    Goto leaf
  directories:
  ; Check from the fixture parent down before the supervisor reopens and
  ; validates the complete ancestry and signed inventory under the fence.
  !macro RequireFolder REGISTER
    System::Call 'kernel32::GetFileAttributesW(w ${REGISTER}) i.r4'
    IntOp $4 $4 & 0x410
    IntCmp $4 0x10 0 refuse refuse
  !macroend
  !insertmacro RequireFolder r3
  !insertmacro RequireFolder r2
  !insertmacro RequireFolder r1
  !insertmacro RequireFolder r0
  StrCpy $2 "$EXEDIR\SumaFile.PilotSupervisor.exe"
  System::Call 'kernel32::GetFileAttributesW(w r2) i.r4'
  IntOp $4 $4 & 0x410
  IntCmp $4 0 0 refuse refuse
  ; Only after validating the fixture path. The supervisor independently
  ; pins the signed inventory and checks all managed owners under its gate.
  StrCpy $UpdateRequested 0
  Call EnterMaintenance
  Call WaitForInstalledProcesses
  ClearErrors
  ExecWait '"$EXEDIR\SumaFile.PilotSupervisor.exe" --bridge-trial "$INSTDIR"' $0
  IfErrors refuse
  SetErrorLevel $0
  !insertmacro ReleaseInstallationDirectory
  !insertmacro ReleaseInstallationGate
  Goto done
  refuse:
  SetErrorLevel 2
  done:
SectionEnd
