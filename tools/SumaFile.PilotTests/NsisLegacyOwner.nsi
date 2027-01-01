; A disposable process for the bridge wait test. Its only operation is
; to wait for the parent test to request a normal exit.
Unicode True
Name "SumaFile inert bridge owner"
OutFile "${OUTFILE}"
RequestExecutionLevel user
SilentInstall silent
AutoCloseWindow true
VIProductVersion "0.0.0.0"
VIAddVersionKey /LANG=1033 "ProductName" "SumaFile bridge tests"
VIAddVersionKey /LANG=1033 "OriginalFilename" "SumaFile.PilotLegacyOwner.exe"
VIAddVersionKey /LANG=1033 "FileDescription" "Inert bridge wait fixture"
VIAddVersionKey /LANG=1033 "FileVersion" "0.0.0.0"
VIAddVersionKey /LANG=1033 "LegalCopyright" "SumaFile Team"

Section
  SetErrorLevel 2
  StrCmpS $EXEFILE "SumaFile.exe" 0 done
  ReadEnvStr $0 "SUMAFILE_BRIDGE_WAIT_PROBE"
  StrLen $1 $0
  StrCmp $1 32 0 done
  System::Call 'shlwapi::StrSpnW(w r0, w "0123456789abcdef") i.r1'
  StrCmp $1 32 0 done
  System::Call 'kernel32::OpenEventW(i 0x100000, i 0, w "Local\SumaFile.Bridge.Release.$0") p.r1'
  StrCmp $1 0 done
  System::Call 'kernel32::WaitForSingleObject(p r1, i 20000) i.r2'
  System::Call 'kernel32::CloseHandle(p r1)'
  StrCmp $2 0 0 done
  ; Distinguish the owner's normal exit from legacy Setup's forced code 0.
  SetErrorLevel 19
  done:
SectionEnd
