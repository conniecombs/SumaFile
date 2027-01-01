; Read-only decision shared by Setup and Uninstall. Never interpret a
; registry command as a path to run.
; Only ERROR_FILE_NOT_FOUND means there is no registered owner.
!macro CheckOwnerKey KEY
  System::Call 'advapi32::RegOpenKeyExW(p 0x80000001, w "${KEY}", i 0, i 1, *p .r1) i.r2'
  ${If} $2 == 0
    System::Call 'advapi32::RegCloseKey(p r1)'
    ClearErrors
  ${ElseIf} $2 != 2
    Goto refuse
  ${EndIf}
!macroend

!macro ReadSetupOwners
  StrCpy $R0 ""
  StrCpy $R1 ""
  StrCpy $R2 ""
  !insertmacro CheckOwnerKey "${PluginKey}"
  ${If} $2 == 0
    ReadRegStr $R0 HKCU "${PluginKey}" "InstallLocation"
    IfErrors refuse
    StrCmp $R0 "" refuse
    ReadRegStr $R1 HKCU "${PluginKey}" "UninstallString"
    IfErrors refuse
    StrCmp $R1 "" refuse
  ${EndIf}
  !insertmacro CheckOwnerKey "${MsiKey}"
  ${If} $2 == 0
    ReadRegStr $R2 HKCU "${MsiKey}" "InstallDir"
    IfErrors refuse
    StrCmp $R2 "" refuse
  ${EndIf}
!macroend

; Check the directory and reparse bits for an ordinary file (0) or
; directory (16). A missing item is allowed only for optional entries.
!macro CheckSetupEntry PATH TYPE OPTIONAL
  System::Call 'kernel32::GetFileAttributesW(w "${PATH}") i.r8 ?e'
  Pop $9
  ${If} $8 == -1
    !if ${OPTIONAL} == 0
      Goto refuse
    !else
      ${If} $9 != 2
      ${AndIf} $9 != 3
        Goto refuse
      ${EndIf}
    !endif
  ${Else}
    IntOp $8 $8 & 0x410
    IntCmp $8 ${TYPE} +2
    Goto refuse
  ${EndIf}
!macroend

!macro DefineSetupOwnership PREFIX
; Walk from the drive down so a redirected parent is rejected before
; probing anything below it. Refuse aliases when comparing owner roots.
; Input $0. Output $0 = existing, missing or invalid.
Function ${PREFIX}InspectSetupPath
  StrCpy $1 $0 2 1
  StrCmp $1 ":\" 0 refuse
  StrLen $1 $0
  ; Leave space for child names and the quoted uninstall command.
  IntOp $2 ${NSIS_MAX_STRLEN} - 100
  ${If} $1 > $2
    Goto refuse
  ${EndIf}
  StrCpy $1 $0 3
  System::Call 'kernel32::GetDriveTypeW(w r1) i.r2'
  ${If} $2 != 2
  ${AndIf} $2 != 3
    Goto refuse
  ${EndIf}
  StrCpy $1 3
  nextChar:
    StrCpy $2 $0 1 $1
    StrCmp $2 ":" refuse
    StrCmp $2 "/" refuse
    StrCmp $2 "\" inspect
    StrCmp $2 "" inspect
    Goto advance
  inspect:
    StrCpy $3 $0 $1
    StrCpy $4 $3 1 -1
    StrCmp $4 "\" refuse
    StrCmp $4 "." refuse
    StrCmp $4 " " refuse
    !insertmacro CheckSetupEntry "$3" 16 1
    ${If} $8 != -1
      System::Call 'kernel32::GetLongPathNameW(w r3, w .r4, i ${NSIS_MAX_STRLEN}) i.r5'
      StrCmp $5 0 refuse
      StrCmp $3 $4 0 refuse
    ${EndIf}
    StrCmp $2 "" done
  advance:
    IntOp $1 $1 + 1
    Goto nextChar
  done:
    StrCpy $0 "existing"
    StrCmp $8 -1 0 +2
    StrCpy $0 "missing"
    Return
  refuse:
    StrCpy $0 "invalid"
FunctionEnd

; Return only a decision in $0. The caller handles messaging and exit codes.
Function ${PREFIX}SetupOwnership
  !insertmacro ReadSetupOwners
  ; One per-user registration owns the shortcuts. Never redirect it to
  ; a different folder, even a new, empty child of the current install.
  ${If} $R0 != ""
  ${OrIf} $R1 != ""
    StrCmpS $R0 $INSTDIR 0 refuse
    StrCmpS $R1 '$\"$INSTDIR\uninstall.exe$\"' 0 refuse
  ${EndIf}
  ${If} $R2 != ""
    ; Windows Installer records a trailing slash. Reject both directions
    ; of nesting as either uninstaller could affect the other installation.
    StrCpy $1 $R2 1 -1
    StrCmp $1 "\" 0 +2
    StrCpy $R2 $R2 -1
    StrCpy $0 $R2
    Call ${PREFIX}InspectSetupPath
    StrCmp $0 "existing" 0 refuse
    StrLen $1 "$R2\"
    StrCpy $2 "$INSTDIR\" $1
    StrCmp $2 "$R2\" refuse
    StrLen $1 "$INSTDIR\"
    StrCpy $2 "$R2\" $1
    StrCmp $2 "$INSTDIR\" refuse
  ${EndIf}
  StrCpy $0 $INSTDIR
  Call ${PREFIX}InspectSetupPath
  StrCmp $0 "invalid" refuse
  StrCmp $0 "missing" fresh
  ${DirState} "$INSTDIR" $0
  StrCmp $0 0 fresh
  StrCmp $0 1 0 refuse
  StrCmp $R0 "" refuse
  !insertmacro CheckSetupEntry "$INSTDIR\uninstall.exe" 0 0
  !insertmacro CheckSetupEntry "$INSTDIR\simplefile-service.exe" 0 0
  !insertmacro CheckSetupEntry "$INSTDIR\SumaFile.exe" 0 1
  ${If} $8 == -1
    !insertmacro CheckSetupEntry "$INSTDIR\SimpleFile.exe" 0 0
  ${EndIf}
  ; Validate each component before the cleanup sections remove a tree.
  !insertmacro CheckSetupEntry "$INSTDIR\tools" 16 1
  !insertmacro CheckSetupEntry "$INSTDIR\tools\7zip" 16 1
  !insertmacro CheckSetupEntry "$INSTDIR\plugins" 16 1
  !insertmacro CheckSetupEntry "$INSTDIR\plugins\com.sumafile.sevenzip" 16 1
  !insertmacro CheckSetupEntry "$INSTDIR\plugins\com.sumafile.remote" 16 1
  !insertmacro CheckSetupEntry "$INSTDIR\plugins\com.sumafile.git" 16 1
  !insertmacro CheckSetupEntry "$INSTDIR\plugins\.sumafile-setup" 16 1
  !insertmacro CheckSetupEntry "$INSTDIR\plugins\.sumafile-setup\com.sumafile.textinspector" 16 1
  !insertmacro CheckSetupEntry "$INSTDIR\plugins\.sumafile-setup\com.sumafile.filemix" 16 1
  !insertmacro CheckSetupEntry "$INSTDIR\plugins\.sumafile-setup\com.sumafile.intelligentautotagger" 16 1
  StrCpy $0 "registered"
  Return
  fresh:
    StrCpy $0 "fresh"
    Return
  refuse:
    StrCpy $0 "refused"
FunctionEnd
!macroend
