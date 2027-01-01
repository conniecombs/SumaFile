; Only the service in this installer may attest to the target's checkpoint.
; Never execute a helper from an installation about to be replaced. The
; read-only role does not start normal service initialization or accept paths.
!macro VerifyUpdateCheckpoint SERVICE
  ${If} $UpdateCheckpoint != ""
    InitPluginsDir
    ClearErrors
    !ifdef SETUP_INVENTORY
      !insertmacro ExtractSetupHost "$PLUGINSDIR\checkpoint"
      SetOutPath "$PLUGINSDIR\checkpoint"
      IfErrors checkpointFailed
      nsExec::ExecToStack /TIMEOUT=240000 '"$PLUGINSDIR\checkpoint\simplefile-service.exe" --verify-setup-trial $UpdateCheckpoint'
    !else
      ; The non-installing gate probe exercises the native reader alone.
      SetOutPath "$PLUGINSDIR\checkpoint"
      File "/oname=verify-setup.exe" "${SERVICE}"
      IfErrors checkpointFailed
      nsExec::ExecToStack /TIMEOUT=120000 '"$PLUGINSDIR\checkpoint\verify-setup.exe" --verify-setup-checkpoint $UpdateCheckpoint'
    !endif
    Pop $0
    Pop $1
    StrCmp $0 "0" checkpointPassed
    checkpointFailed:
      SetErrorLevel 6
      Abort "Saved settings or transfers changed. Check for updates again."
    checkpointPassed:
  ${EndIf}
!macroend

; Called only after VerifyUpdateCheckpoint has extracted the new service.
; An unsigned target may be used manually, never for this checked handoff.
!macro VerifyUpdateSource
  !ifdef SETUP_INVENTORY
    nsExec::ExecToStack /TIMEOUT=240000 '"$PLUGINSDIR\checkpoint\simplefile-service.exe" --verify-setup-source $UpdateCheckpoint $UpdateSource'
    Pop $0
    Pop $UpdateContinuity
    StrCmp $0 "0" 0 sourceFailed
    !insertmacro RequireUpdateHex $UpdateContinuity 64 sourceFailed
    Goto sourcePassed
    sourceFailed:
  !endif
  SetErrorLevel 6
  Abort "The installed files or components changed. Check for updates again."
  !ifdef SETUP_INVENTORY
    sourcePassed:
  !endif
!macroend

; A V2 update must still own this directory and the selected components.
; Check the new files from the private host while the old registration and
; generated uninstaller still exist and maintenance excludes other launches.
!macro VerifyUpdateTarget
  ${If} $UpdateCheckpoint != ""
    !ifdef SETUP_INVENTORY
      Call SetupOwnership
      StrCmp $0 "registered" 0 targetFailed
      Call UpdateChoicesMatch
      StrCmp $0 "1" 0 targetFailed
      ClearErrors
      SetOutPath "$PLUGINSDIR\checkpoint"
      IfErrors targetFailed
      nsExec::ExecToStack /TIMEOUT=240000 '"$PLUGINSDIR\checkpoint\simplefile-service.exe" --verify-setup-target $UpdateCheckpoint $UpdateContinuity'
      Pop $0
      Pop $UpdateActivation
      StrCmp $0 "0" 0 targetFailed
      !insertmacro RequireUpdateHex $UpdateActivation 64 targetFailed
      Goto targetPassed
      targetFailed:
    !endif
    SetErrorLevel 8
    Abort "SumaFile could not verify the updated installation. Run Setup again to repair it before starting SumaFile."
    !ifdef SETUP_INVENTORY
      targetPassed:
    !endif
  ${EndIf}
!macroend

; Registration is complete and maintenance has ended. The private helper
; verifies the installed readers and starts the desktop at most once.
; A late or missing response must never cause a second ordinary launch.
!macro ActivateCheckedSetup
  !ifdef SETUP_INVENTORY
    ClearErrors
    SetOutPath "$PLUGINSDIR\checkpoint"
    IfErrors activationFailed
    ; Allow a second, read-only reader trial and selection of the retained
    ; generation if the candidate exits unsuccessfully before readiness.
    nsExec::ExecToStack /TIMEOUT=600000 '"$PLUGINSDIR\checkpoint\simplefile-service.exe" --activate-setup $UpdateCheckpoint $UpdateActivation'
    Pop $0
    Pop $1
    StrCmp $0 "0" 0 activationFailed
    StrCmp $1 "" activationPassed
    StrCmp $1 "restored" 0 activationFailed
    SetErrorLevel 11
    DetailPrint "SumaFile failed to start. The previous version was restored. Open SumaFile when ready."
    Goto activationPassed
    activationFailed:
  !endif
  SetErrorLevel 10
  DetailPrint "SumaFile startup was not confirmed. Check the desktop. If launch is blocked, run Setup to repair it."
  !ifdef SETUP_INVENTORY
    activationPassed:
  !endif
!macroend
