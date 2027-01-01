; Different target folders have different installation locks, but share one
; HKCU registration and one set of shortcuts. Serialize those decisions across
; Windows sessions, including the first install when no directory exists.
!macro ReserveSetupRegistration
  ; GetCurrentProcessToken() is the -4 pseudo-handle. TokenUser (1) starts
  ; with a SID pointer. The header and SECURITY_MAX_SID_SIZE fit in 128 bytes.
  System::Alloc 128
  Pop $0
  StrCmp $0 0 registrationBusy
  System::Call 'advapi32::GetTokenInformation(p -4, i 1, p r0, i 128, *i .r1) i.r2'
  ${If} $2 != 0
    System::Call '*$0(p .r1)'
    System::Call 'advapi32::ConvertSidToStringSidW(p r1, *p .r3) i.r2'
  ${EndIf}
  System::Free $0
  StrCmp $2 0 registrationBusy
  System::Call 'kernel32::lstrcpynW(w .r4, p r3, i ${NSIS_MAX_STRLEN}) p.r2'
  System::Call 'kernel32::LocalFree(p r3)'
  StrCmp $2 0 registrationBusy
  StrCmp $4 "" registrationBusy

  ; Only a new object authorizes maintenance. The non-inheritable handle
  ; lives until Setup exits, including activation, cancellation and errors.
  System::Call 'kernel32::CreateMutexExW(p 0, w "${SetupRegistration}.$4", i 0, i 0x100000) p.r0 ?e'
  Pop $1
  StrCmp $0 0 registrationBusy
  StrCmp $1 183 registrationBusy registrationReserved
  registrationBusy:
    MessageBox MB_OK|MB_ICONSTOP "Cannot reserve this user's SumaFile registration. Close other SumaFile Setup or Uninstall windows and try again." /SD IDOK
    SetErrorLevel 3
    Abort
  registrationReserved:
!macroend
