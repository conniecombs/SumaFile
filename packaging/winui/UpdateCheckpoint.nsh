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
    nsExec::ExecToStack /TIMEOUT=120000 '"$PLUGINSDIR\checkpoint\simplefile-service.exe" --verify-setup-source $UpdateSource'
    Pop $0
    Pop $1
    StrCmp $0 "0" sourcePassed
  !endif
  SetErrorLevel 6
  Abort "The installed files or components changed. Check for updates again."
  !ifdef SETUP_INVENTORY
    sourcePassed:
  !endif
!macroend
