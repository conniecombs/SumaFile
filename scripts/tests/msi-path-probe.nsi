; Decision only. The sibling control detects a misconfigured or stale key.
Unicode True
!include "FileFunc.nsh"
!include "LogicLib.nsh"
!define PluginKey "Software\SumaFile\NSIS-LifecycleSmoke"
!define MsiKey "Software\SumaFile\WinUI-LifecycleSmoke"
!include "..\..\packaging\winui\SetupOwnership.nsh"
!insertmacro DefineSetupOwnership ""
Name "SumaFile Setup ownership check"
OutFile "${PROBE}"
RequestExecutionLevel user
SilentInstall silent
Section
  Call SetupOwnership
  StrCmp $0 "fresh" 0 +2
  SetErrorLevel 20
  StrCmp $0 "refused" 0 +2
  SetErrorLevel 22
SectionEnd
