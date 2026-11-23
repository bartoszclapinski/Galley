; Galley for Windows: an installer with a wizard (NSIS, Modern UI 2).
;
; A welcome page that says what gets installed where, a folder choice, and a finish page. Always for the
; current Windows user only (no administrator rights, nothing outside the chosen folder and the user's own
; registry keys). The app's data lives elsewhere (GALLEY_HOME, default %USERPROFILE%\.galley) and is never
; touched here, neither on update nor on uninstall.
;
; Built by scripts/publish.ps1:  makensis /DVERSION=0.2.0 /DSOURCE=<folder with the app> /DOUTPUT=<setup.exe> galley.nsi
;
; For updates the app starts the downloaded installer itself:  Galley-Setup-x.exe /S /RELAUNCH /D=<install folder>
; (/S = no windows, /RELAUNCH = start Galley again afterwards, /D must be last and unquoted).

Unicode true
SetCompressor /SOLID lzma
RequestExecutionLevel user
ManifestDPIAware true

!ifndef VERSION
  !error "VERSION is not set"
!endif
!ifndef SOURCE
  !error "SOURCE is not set"
!endif
!ifndef OUTPUT
  !define OUTPUT "Galley-Setup-${VERSION}.exe"
!endif

!define APP "Galley"
!define EXE "Galley.Desktop.exe"
!define CLI "galley.exe"
!define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\Galley"
!define APP_KEY "Software\Galley"

Name "${APP}"
OutFile "${OUTPUT}"
; The default folder; an earlier install's folder is offered instead, so an update or a re-install lands in the same place.
InstallDir "$LOCALAPPDATA\Programs\${APP}"
InstallDirRegKey HKCU "${APP_KEY}" "InstallDir"
ShowInstDetails nevershow
ShowUninstDetails nevershow
BrandingText "${APP} ${VERSION}"

VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "${APP}"
VIAddVersionKey "FileDescription" "${APP} installer"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "Bartosz Clapinski"

!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"

!define MUI_ABORTWARNING

!define MUI_WELCOMEPAGE_TITLE "${APP} ${VERSION}"
!define MUI_WELCOMEPAGE_TEXT "A command center for AI coding agents: it runs them in parallel git worktrees, checks their work against the ticket's intent, and keeps the decisions with you.$\r$\n$\r$\nInstalled for your Windows user only, no administrator rights needed. You can pick the folder on the next page; the app takes about 280 MB.$\r$\n$\r$\nGalley's data (the event log, worktrees, the speech model) is kept separately, in %USERPROFILE%\.galley or where the GALLEY_HOME environment variable points, and stays after an update or uninstall.$\r$\n$\r$\nThe command line (galley) is put on your PATH."
!insertmacro MUI_PAGE_WELCOME

!define MUI_DIRECTORYPAGE_TEXT_TOP "Galley will be installed in the folder below. To put it elsewhere, for example on another drive, click Browse and pick a folder."
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES

!define MUI_FINISHPAGE_TITLE "${APP} is installed"
!define MUI_FINISHPAGE_TEXT "Installed in:$\r$\n$INSTDIR$\r$\n$\r$\nStart it from the Start Menu (Galley). In a new terminal the command line is available as: galley$\r$\n$\r$\nTo remove it: Settings > Apps > Galley. Your data stays."
!define MUI_FINISHPAGE_RUN "$INSTDIR\${EXE}"
!define MUI_FINISHPAGE_RUN_TEXT "Start Galley now"
!insertmacro MUI_PAGE_FINISH

!define MUI_WELCOMEPAGE_TITLE "Uninstall ${APP}"
!define MUI_WELCOMEPAGE_TEXT "This removes ${APP} ${VERSION} from:$\r$\n$INSTDIR$\r$\n$\r$\nYour data (the event log, worktrees, settings) in %USERPROFILE%\.galley or GALLEY_HOME is kept. Delete that folder yourself if you want it gone.$\r$\n$\r$\nClose Galley first, and let running agents finish."
!insertmacro MUI_UNPAGE_WELCOME
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"

; ── helpers ─────────────────────────────────────────────────────────────────────────────────────────────

; $0 = "1" when a process with the image name on the stack is running.
!macro IsRunning IMAGE
  nsExec::ExecToStack 'cmd /c tasklist /FI "IMAGENAME eq ${IMAGE}" /NH | find /I "${IMAGE}"'
  Pop $0 ; exit code of find: 0 = found
  Pop $1 ; output
  ${If} $0 == "0"
    StrCpy $0 "1"
  ${Else}
    StrCpy $0 "0"
  ${EndIf}
!macroend

; Nothing may be using the app's files: running agents are never killed, and the app is asked to be closed.
!macro WaitUntilFree UN
Function ${UN}WaitUntilFree
  ; After an update the app has just started this installer and is on its way out: give it a moment.
  StrCpy $2 0
  wait_app:
    !insertmacro IsRunning "${EXE}"
    ${If} $0 == "1"
      IntOp $2 $2 + 1
      ${If} $2 < 20
        Sleep 500
        Goto wait_app
      ${EndIf}
      ${If} ${Silent}
        SetErrorLevel 3
        Abort
      ${EndIf}
      MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "Galley is running. Close it, then click Retry." IDRETRY retry_app
      Abort
      retry_app:
        StrCpy $2 0
        Goto wait_app
    ${EndIf}

  check_agents:
    !insertmacro IsRunning "${CLI}"
    ${If} $0 == "1"
      ${If} ${Silent}
        SetErrorLevel 4
        Abort
      ${EndIf}
      MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "Agents are still working (galley.exe is running). Let them finish or stop them in Galley, then click Retry. They are not stopped for you." IDRETRY check_agents
      Abort
    ${EndIf}
FunctionEnd
!macroend
!insertmacro WaitUntilFree ""
!insertmacro WaitUntilFree "un."

; ── install ─────────────────────────────────────────────────────────────────────────────────────────────

Section "Galley" SecMain
  SectionIn RO
  Call WaitUntilFree

  ; The folder must be Galley's alone, because an update and the uninstaller empty it: either it already holds
  ; Galley (the marker written below), or it is new or empty. A folder with anything else in it is refused,
  ; so nothing of the user's can ever be deleted.
  ${If} ${FileExists} "$INSTDIR\.galley-app"
    RMDir /r "$INSTDIR" ; an update replaces the app's files completely: nothing of the old version lingers
  ${ElseIf} ${FileExists} "$INSTDIR\*.*"
    FindFirst $4 $5 "$INSTDIR\*.*"
    not_empty_loop:
      ${If} $5 == ""
        Goto folder_ok
      ${EndIf}
      ${If} $5 != "."
      ${AndIf} $5 != ".."
        FindClose $4
        ${If} ${Silent}
          SetErrorLevel 5
          Abort
        ${EndIf}
        MessageBox MB_OK|MB_ICONEXCLAMATION "The folder $INSTDIR is not empty. Galley needs a folder of its own: pick a new or an empty one (for example $INSTDIR\Galley)."
        Abort
      ${EndIf}
      FindNext $4 $5
      Goto not_empty_loop
    folder_ok:
    FindClose $4
  ${EndIf}

  SetOutPath "$INSTDIR"
  File /r "${SOURCE}\*.*"
  FileOpen $3 "$INSTDIR\.galley-app" w
  FileWrite $3 "${VERSION}"
  FileClose $3
  WriteUninstaller "$INSTDIR\Uninstall Galley.exe"

  CreateShortCut "$SMPROGRAMS\${APP}.lnk" "$INSTDIR\${EXE}"

  WriteRegStr HKCU "${APP_KEY}" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "${APP_KEY}" "Version" "${VERSION}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayName" "${APP}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "Publisher" "Bartosz Clapinski"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayIcon" "$INSTDIR\${EXE}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "UninstallString" '"$INSTDIR\Uninstall Galley.exe"'
  WriteRegStr HKCU "${UNINSTALL_KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall Galley.exe" /S'
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoRepair" 1
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "EstimatedSize" "$0"

  ; The command line on the user's PATH: Galley's own code changes that one entry and nothing else.
  nsExec::Exec '"$INSTDIR\${CLI}" path add'
  Pop $0
SectionEnd

Function .onInstSuccess
  ; After a silent update the app comes back by itself.
  ${GetParameters} $R0
  ${GetOptions} $R0 "/RELAUNCH" $R1
  ${IfNot} ${Errors}
    Exec '"$INSTDIR\${EXE}"'
  ${EndIf}
FunctionEnd

; ── uninstall ───────────────────────────────────────────────────────────────────────────────────────────

Section "Uninstall"
  Call un.WaitUntilFree

  nsExec::Exec '"$INSTDIR\${CLI}" path remove'
  Pop $0

  Delete "$SMPROGRAMS\${APP}.lnk"
  ; Only a folder this installer filled is removed; anything else is left alone.
  ${If} ${FileExists} "$INSTDIR\.galley-app"
    RMDir /r "$INSTDIR"
  ${EndIf}

  DeleteRegKey HKCU "${UNINSTALL_KEY}"
  DeleteRegKey HKCU "${APP_KEY}"
SectionEnd
