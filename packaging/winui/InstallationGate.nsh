; Same physical directory key as FileRevision.InstallationKey and writer_mode.rs.
; Launchers share an event. Only the creator of a new mutex can do maintenance.
; A crash closes both handles without relying on a lock file or PID.
Var InstallationLease
Var InstallationDirectory
Var UpdateRequested

!macro ParseUpdateHandoff
  StrCpy $UpdateRequested 0
  ${If} ${Silent}
    ClearErrors
    ${GetOptions} $R0 "/SumaFileUpdate" $R1
    ${IfNot} ${Errors}
    ${AndIf} $R1 == ""
      StrCpy $UpdateRequested 1
    ${EndIf}
    ClearErrors
  ${EndIf}
!macroend

!macro DefineInstallationGate PREFIX
Function ${PREFIX}EnterMaintenance
  ; The caller checks ownership first and repeats it under the gate.
  System::Call 'kernel32::CreateFileW(w "$INSTDIR", i 0x80, i 3, p 0, i 3, i 0x02200000, p 0) p.r0'
  StrCmp $0 -1 unavailable
  StrCpy $InstallationDirectory $0
  System::Alloc 52
  Pop $1
  StrCmp $1 0 unavailable
  System::Call 'kernel32::GetFileInformationByHandle(p r0, p r1) i.r2'
  ; Attributes, six time words, volume serial, size, link count, file index.
  System::Call '*$1(i .r3, i, i, i, i, i, i, i .r4, i, i, i, i .r5, i .r6)'
  System::Free $1
  StrCmp $2 0 unavailable
  IntOp $3 $3 & 0x410
  StrCmp $3 16 0 unavailable
  IntOp $3 $5 | $6
  StrCmp $3 0 unavailable
  IntFmt $4 "%08X" $4
  IntFmt $5 "%08X" $5
  IntFmt $6 "%08X" $6
  StrCpy $3 "Global\SumaFile.Install.v1.$4.$5.$6"
  StrCpy $4 0
  reserve:
    System::Call 'kernel32::CreateMutexExW(p 0, w r3, i 0, i 0x100000) p.r0 ?e'
    Pop $1
    StrCmp $0 0 busy
    StrCmp $1 183 unavailable
    StrCpy $InstallationLease $0
    Return
  busy:
    ; Only the in-app handoff waits for draining launchers. Never wait
    ; for a competing installer, an access failure or a missing identity.
    StrCmp $UpdateRequested 1 0 unavailable
    StrCmp $1 6 0 unavailable
    IntCmp $4 120 unavailable 0 unavailable
    Sleep 250
    IntOp $4 $4 + 1
    Goto reserve
  unavailable:
    MessageBox MB_OK|MB_ICONSTOP "Close all windows and tasks in $INSTDIR and finish other setup operations before trying again." /SD IDOK
    SetErrorLevel 3
    Abort "Could not reserve this SumaFile installation."
FunctionEnd
!macroend

!macro ReleaseInstallationDirectory
  System::Call 'kernel32::CloseHandle(p $InstallationDirectory)'
  StrCpy $InstallationDirectory ""
!macroend

!macro ReleaseInstallationGate
  System::Call 'kernel32::CloseHandle(p $InstallationLease)'
  StrCpy $InstallationLease ""
!macroend
