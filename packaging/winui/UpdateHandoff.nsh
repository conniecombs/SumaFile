; Parse only the two in-app command lines. The managed bridge does not
; accept either switch and shares just the installation gate.
Var UpdateCheckpoint
Var UpdateSource

; Both the in-app handoff and the private reader's response become command
; arguments. Require fixed-length lowercase hex before either is used.
!macro RequireUpdateHex VALUE LENGTH FAILURE
  StrLen $R2 ${VALUE}
  StrCmp $R2 ${LENGTH} 0 ${FAILURE}
  StrCpy $R2 0
  ${FAILURE}_nextDigit:
    StrCpy $R3 ${VALUE} 1 $R2
    StrCpy $R4 0
    ${FAILURE}_matchDigit:
      StrCpy $R5 "0123456789abcdef" 1 $R4
      StrCmp $R5 "" ${FAILURE}
      IntOp $R4 $R4 + 1
      StrCmpS $R3 $R5 +1 ${FAILURE}_matchDigit
    IntOp $R2 $R2 + 1
    IntCmp $R2 ${LENGTH} +1 ${FAILURE}_nextDigit ${FAILURE}
!macroend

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
      !insertmacro RequireUpdateHex $UpdateCheckpoint 192 invalidHandoff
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
