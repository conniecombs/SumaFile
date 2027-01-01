; Maintenance handles vanish on a crash. The empty directory survives
; until the private service confirms the registered, signed generation.
; The desktop, supervisor and native writers all refuse this name.
!define PendingSetup "$INSTDIR\SumaFile.Setup.pending"
!ifdef SETUP_INVENTORY
  Var PendingAdmission
!endif

!macro BeginUpdateAdmission
  ${If} $UpdateCheckpoint != ""
    !ifdef SETUP_INVENTORY
      ; Fail if anything appeared after the original inventory check.
      System::Call 'kernel32::CreateDirectoryW(w "${PendingSetup}", p 0) i.r0'
      StrCmp $0 1 0 admissionFailed
      StrCpy $PendingAdmission "checked"
      Goto admissionReady
    !else
      Goto admissionFailed
    !endif
  ${EndIf}

  System::Call 'kernel32::GetFileAttributesW(w "${PendingSetup}") i.r0 ?e'
  Pop $1
  ${If} $0 == -1
    StrCmp $1 2 admissionReady admissionFailed
  ${EndIf}
  !ifdef SETUP_INVENTORY
    ; A previous replacement stopped. Only a manual signed repair may
    ; continue. Never enter a link, claim a file or clear unknown data.
    StrCmp $UpdateRequested 1 admissionFailed
    IntOp $0 $0 & 0x410
    StrCmp $0 16 0 admissionFailed
    ${DirState} "${PendingSetup}" $0
    StrCmp $0 0 0 admissionFailed
    InitPluginsDir
    ClearErrors
    !insertmacro ExtractSetupHost "$PLUGINSDIR\checkpoint"
    IfErrors admissionFailed
    StrCpy $PendingAdmission "repair"
    Goto admissionReady
  !endif
  admissionFailed:
    SetErrorLevel 9
    Abort "SumaFile could not start replacement. Run the signed Setup manually to repair the installation."
  admissionReady:
!macroend

!macro FinishUpdateAdmission
  !ifdef SETUP_INVENTORY
    ${If} $PendingAdmission != ""
      ClearErrors
      SetOutPath "$PLUGINSDIR\checkpoint"
      IfErrors registrationFailed
      ${If} $PendingAdmission == "checked"
        nsExec::ExecToStack /TIMEOUT=240000 '"$PLUGINSDIR\checkpoint\simplefile-service.exe" --verify-setup-registration $UpdateCheckpoint $UpdateActivation'
      ${ElseIf} $PendingAdmission == "repair"
        nsExec::ExecToStack /TIMEOUT=240000 '"$PLUGINSDIR\checkpoint\simplefile-service.exe" --verify-setup-repair'
      ${Else}
        Goto registrationFailed
      ${EndIf}
      Pop $0
      Pop $1
      StrCmp $0 "0" 0 registrationFailed
      Call SetupOwnership
      StrCmp $0 "registered" 0 registrationFailed
      Call UpdateChoicesMatch
      StrCmp $0 "1" 0 registrationFailed
      ; RemoveDirectoryW cannot remove a nonempty directory. No recursion.
      System::Call 'kernel32::RemoveDirectoryW(w "${PendingSetup}") i.r0'
      StrCmp $0 1 0 registrationFailed
    ${EndIf}
  !endif
!macroend
