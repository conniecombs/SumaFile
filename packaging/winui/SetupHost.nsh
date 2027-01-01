; Extract the same host and both lists for a clean reader trial and the
; actual installation. Optional plugin sections run only in the latter.
!macro ExtractSetupHost ROOT
  SetOutPath "${ROOT}"
  File /r /x plugins "${PAYLOAD}\*.*"
  !ifdef SETUP_INVENTORY
    File "${SETUP_INVENTORY}\SumaFile.Setup.inventory.json"
    File "${SETUP_INVENTORY}\SumaFile.Setup.inventory.json.sig"
  !endif
  SetOutPath "${ROOT}\plugins"
  File "${PAYLOAD}\plugins\bundled.json"
  SetOutPath "${ROOT}\plugins\.sumafile-setup"
  File "${SETUP_PLUGINS}\bundled.json"
!macroend
