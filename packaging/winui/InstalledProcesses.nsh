; Operate on one installation, even when the user runs another installed or
; portable copy. Query and stop via the same handle so PID reuse is harmless.
; PROCESSENTRY32W depends on the bitness of the setup, not the target process.
!if ${NSIS_PTR_SIZE} > 4
  !define SF_PROCESS_SIZE 568
  !define SF_EXE_OFFSET 44
!else
  !define SF_PROCESS_SIZE 556
  !define SF_EXE_OFFSET 36
!endif

!macro DefineStopInstalledProcesses PREFIX
Function ${PREFIX}StopInstalledProcesses
  StrCpy $WasRunning 0
  ; An incomplete inventory must not authorize a partial shutdown. Check
  ; every candidate first, then stop through freshly verified handles, then
  ; refuse a relaunch before allowing extraction or removal.
  StrCpy $R8 "inspect"
  scan:
  System::Call 'kernel32::CreateToolhelp32Snapshot(i 2, i 0) p.r0'
  StrCmp $0 -1 failed
  System::Alloc ${SF_PROCESS_SIZE}
  Pop $1
  StrCmp $1 0 freeSnapshot
  System::Call '*$1(i ${SF_PROCESS_SIZE})'
  System::Call 'kernel32::Process32FirstW(p r0, p r1) i.r2'
  StrCmp $2 0 freeEntry
  IntPtrOp $3 $1 + ${SF_EXE_OFFSET}
  nextImage:
    System::Call '*$3(&w260 .r4)'
    StrCpy $5 "$INSTDIR\$4"
    StrCmp $4 "SumaFile.exe" inspect
    StrCmp $4 "SimpleFile.exe" inspect
    StrCmp $4 "SimpleFile.App.exe" inspect
    StrCmp $4 "simplefile-service.exe" inspect
    StrCmp $4 "sumafile-media.exe" inspect
    StrCmp $4 "sumafile-video.exe" inspect
    StrCpy $5 "$INSTDIR\plugins\com.sumafile.sevenzip\$4"
    StrCmp $4 "sumafile-sevenzip-backend.exe" inspect
    StrCpy $5 "$INSTDIR\plugins\com.sumafile.remote\$4"
    StrCmp $4 "sumafile-remote-backend.exe" inspect
    StrCpy $5 "$INSTDIR\plugins\com.sumafile.git\$4"
    StrCmp $4 "sumafile-git-backend.exe" inspect advance
  inspect:
    System::Call '*$1(i, i, i .r6)'
    ; SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_TERMINATE
    StrCpy $R9 "stop"
    System::Call 'kernel32::OpenProcess(i 0x101001, i 0, i r6) p.r7 ?e'
    Pop $2
    StrCmp $7 0 0 query
    ; ERROR_INVALID_PARAMETER for a vanished PID. On access denied a
    ; query-only handle can still prove that another copy is unrelated.
    StrCmp $2 87 advance
    StrCpy $R9 "query"
    System::Call 'kernel32::OpenProcess(i 0x1000, i 0, i r6) p.r7 ?e'
    Pop $2
    StrCmp $7 0 0 query
    StrCmp $2 87 advance freeEntry
  query:
    System::Call 'kernel32::QueryFullProcessImageNameW(p r7, i 0, w .r8, *i ${NSIS_MAX_STRLEN}) i.r9'
    StrCmp $9 0 requireGone
    StrCmp $8 $5 0 closeHandle
    StrCmp $R9 "stop" 0 requireGone
    StrCmp $R8 "inspect" closeHandle
    StrCmp $R8 "confirm" requireGone
    System::Call 'kernel32::TerminateProcess(p r7, i 0) i.r9'
    StrCmp $9 0 waitForExit
    StrCmp $4 "SumaFile.exe" 0 waitForExit
    StrCpy $WasRunning 1
  waitForExit:
    System::Call 'kernel32::WaitForSingleObject(p r7, i 5000) i.r9'
    StrCmp $9 0 closeHandle stillOpen
  requireGone:
    ; A failed image query is harmless only after a verified process exit.
    System::Call 'kernel32::WaitForSingleObject(p r7, i 0) i.r9'
    StrCmp $9 0 closeHandle
  stillOpen:
    System::Call 'kernel32::CloseHandle(p r7)'
    Goto freeEntry
  closeHandle:
    System::Call 'kernel32::CloseHandle(p r7)'
  advance:
    System::Call 'kernel32::Process32NextW(p r0, p r1) i.r2 ?e'
    Pop $9
    StrCmp $2 0 0 nextImage
    ; Only ERROR_NO_MORE_FILES proves that the snapshot was exhausted.
    StrCmp $9 18 0 freeEntry
    System::Free $1
    System::Call 'kernel32::CloseHandle(p r0)'
    StrCmp $R8 "inspect" 0 +3
    StrCpy $R8 "stop"
    Goto scan
    StrCmp $R8 "stop" 0 +3
    StrCpy $R8 "confirm"
    Goto scan
    Return

  freeEntry:
    System::Free $1
  freeSnapshot:
    System::Call 'kernel32::CloseHandle(p r0)'
  failed:
    MessageBox MB_OK|MB_ICONSTOP "Close the copy of SumaFile in $INSTDIR and run setup again." /SD IDOK
    SetErrorLevel 3
    Abort "Could not close SumaFile in $INSTDIR."
FunctionEnd
!macroend
