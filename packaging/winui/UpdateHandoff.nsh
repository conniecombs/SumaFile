; Parse only the two in-app command lines. The managed bridge does not
; accept either switch and shares just the installation gate.
Var UpdateCheckpoint
Var UpdateSource

!macro ParseUpdateHandoff
  StrCpy $UpdateRequested 0
  StrCpy $UpdateCheckpoint ""
  StrCpy $UpdateSource ""
  ClearErrors
  ${GetOptions} $R0 "/SumaFileUpdate" $R1
  ${IfNot} ${Errors}
    ; Keep the exact switch used by older installed clients. A malformed
    ; checkpoint must never become a manual or legacy upgrade.
    ${IfNot} ${Silent}
      Goto invalidHandoff
    ${EndIf}
    ${If} $R1 == ""
      ; A second or empty update switch must not downgrade a V2 handoff.
      StrCmpS $R0 "/S /SumaFileUpdate" 0 invalidHandoff
    ${Else}
      StrCpy $UpdateCheckpoint $R1 "" 3
      StrCmpS $R1 "V2=$UpdateCheckpoint" 0 invalidHandoff
      ; NSIS consumes the final /D= argument before GetParameters.
      StrCmpS $R0 "/S /SumaFileUpdateV2=$UpdateCheckpoint" 0 invalidHandoff
      StrLen $R2 $UpdateCheckpoint
      StrCmp $R2 192 0 invalidHandoff
      StrCpy $R2 0
      nextDigit:
        StrCpy $R3 $UpdateCheckpoint 1 $R2
        StrCpy $R4 0
        matchDigit:
          StrCpy $R5 "0123456789abcdef" 1 $R4
          StrCmp $R5 "" invalidHandoff
          IntOp $R4 $R4 + 1
          StrCmpS $R3 $R5 +1 matchDigit
        IntOp $R2 $R2 + 1
        IntCmp $R2 192 +1 nextDigit invalidHandoff
      ; Workspace, transfers and installed Setup are three SHA-256 values.
      StrCpy $UpdateSource $UpdateCheckpoint "" 128
      StrCpy $UpdateCheckpoint $UpdateCheckpoint 128
    ${EndIf}
    StrCpy $UpdateRequested 1
  ${EndIf}
  Goto handoffParsed
  invalidHandoff:
    SetErrorLevel 6
    Abort "Invalid update checkpoint."
  handoffParsed:
  ClearErrors
!macroend
