; Galley for Windows: an installer with a wizard (NSIS, Modern UI 2).
;
; A welcome page that says what gets installed where, a folder choice, and a finish page. Always for the
; current Windows user only (no administrator rights, nothing outside the chosen folder and the user's own
; registry keys). The app's data lives elsewhere (GALLEY_HOME, default %USERPROFILE%\.galley) and is never
; touched here, neither on update nor on uninstall.
;
; Nothing is ever deleted that this installer did not put there. Every install carries the list of its own
; files (.galley-files, written by scripts/publish.ps1). An update removes the files on the old list and puts
; the new ones in their place; the uninstaller removes the files on its list. Whatever else is in the folder
; stays, and the folder itself is removed only when it is empty.
;
; The new version is unpacked beside the old one first (.galley-new inside the install folder). Only when all
; of it is there are the old files removed and the new ones moved into place, which takes a moment. So an
; unpacking that fails (a full disk, a file that cannot be written) leaves the installed version as it was.
;
; For trying the installer out without touching the user's registration:  /DTESTMODE  leaves out the shortcut,
; the registry entries and the PATH entry.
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
!include "TextFunc.nsh"
!include "StrFunc.nsh"
${StrStr}
${UnStrStr}
!insertmacro TrimNewLines
!insertmacro un.TrimNewLines

!define MARKER ".galley-app"
!define FILE_LIST ".galley-files"
!define STAGE ".galley-new"

!if /FileExists "${SOURCE}\${FILE_LIST}"
!else
  !error "SOURCE has no ${FILE_LIST}: the installer moves and later removes its files by that list (scripts/publish.ps1 writes it)"
!endif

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
!define MUI_WELCOMEPAGE_TEXT "This removes ${APP} ${VERSION} from:$\r$\n$INSTDIR$\r$\n$\r$\nOnly Galley's own program files are removed; anything else in that folder is left where it is. Your data (the event log, worktrees, settings) in %USERPROFILE%\.galley or GALLEY_HOME is kept. Delete that folder yourself if you want it gone.$\r$\n$\r$\nClose Galley first, and let running agents finish."
!insertmacro MUI_UNPAGE_WELCOME
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"

; ── helpers ─────────────────────────────────────────────────────────────────────────────────────────────

; $0 = "1" when the program FILE of this folder is running. Windows does not let a running program's file be
; opened for writing, so that is what is tried: it asks about this copy and no other (a development build or a
; copy elsewhere with the same name does not count), and it needs no other program to answer. A file that
; cannot be opened for any other reason counts as in use too: when it cannot be told, nothing is removed.
; A file that is not there is free.
!macro IsRunning IMAGE
  StrCpy $0 "0"
  ${If} ${FileExists} "$INSTDIR\${IMAGE}"
    ClearErrors
    FileOpen $1 "$INSTDIR\${IMAGE}" a
    ${If} ${Errors}
      StrCpy $0 "1"
    ${Else}
      FileClose $1
    ${EndIf}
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
        !if "${UN}" == ""
          ; An update the app started: the app has closed for it. It is started again and told why nothing was installed.
          ${GetParameters} $R0
          ClearErrors
          ${GetOptions} $R0 "/RELAUNCH" $R1
          ${IfNot} ${Errors}
            Exec '"$INSTDIR\${EXE}" --update-failed=4'
          ${EndIf}
        !endif
        SetErrorLevel 4
        Abort
      ${EndIf}
      MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "Agents are still working (galley.exe in this folder is running). Let them finish or stop them in Galley, then click Retry. They are not stopped for you." IDRETRY check_agents
      Abort
    ${EndIf}
FunctionEnd
!macroend
!insertmacro WaitUntilFree ""
!insertmacro WaitUntilFree "un."

; Removes the files an install put into $INSTDIR, by its own list: lines "F|relative\file" and "D|relative\folder"
; (folders deepest first). A folder is removed only when it is empty by then. A line that would leave $INSTDIR
; is skipped. Without a list (an install from before lists were kept) nothing is removed.
!macro RemoveInstalled UN
Function ${UN}RemoveInstalled
  ${IfNot} ${FileExists} "$INSTDIR\${FILE_LIST}"
    Return
  ${EndIf}

  ClearErrors
  FileOpen $6 "$INSTDIR\${FILE_LIST}" r
  ${If} ${Errors}
    Return
  ${EndIf}

  ${Do}
    ClearErrors
    FileRead $6 $7
    ${If} ${Errors}
      ${ExitDo}
    ${EndIf}
    !if "${UN}" == ""
      ${TrimNewLines} "$7" $7
    !else
      ${un.TrimNewLines} "$7" $7
    !endif
    StrCpy $8 $7 2    ; "F|" or "D|"
    StrCpy $9 $7 "" 2 ; the relative path
    ${If} $9 == ""
      ${Continue}
    ${EndIf}
    !if "${UN}" == ""
      ${StrStr} $R1 "$9" ".."
      ${StrStr} $R2 "$9" ":"
    !else
      ${UnStrStr} $R1 "$9" ".."
      ${UnStrStr} $R2 "$9" ":"
    !endif
    StrCpy $R3 $9 1
    ${If} $R1 != ""
    ${OrIf} $R2 != ""
    ${OrIf} $R3 == "\"
    ${OrIf} $R3 == "/"
      ${Continue} ; not a path inside this folder
    ${EndIf}
    ${If} $8 == "F|"
      Delete "$INSTDIR\$9"
    ${ElseIf} $8 == "D|"
      RMDir "$INSTDIR\$9" ; without /r: only when nothing is left in it
    ${EndIf}
  ${Loop}
  FileClose $6
  Delete "$INSTDIR\${FILE_LIST}"
FunctionEnd
!macroend
!insertmacro RemoveInstalled ""
!insertmacro RemoveInstalled "un."

; Moves what was unpacked into $INSTDIR\${STAGE} into $INSTDIR, by the new version's list, and takes the emptied
; staging folders away. $R5 = "1" when a file could not be put in place (it then still waits in the staging folder).
Function MoveStaged
  StrCpy $R5 "0"
  ClearErrors
  FileOpen $6 "$INSTDIR\${STAGE}\${FILE_LIST}" r
  ${If} ${Errors}
    StrCpy $R5 "1"
    Return
  ${EndIf}
  ${Do}
    ClearErrors
    FileRead $6 $7
    ${If} ${Errors}
      ${ExitDo}
    ${EndIf}
    ${TrimNewLines} "$7" $7
    StrCpy $8 $7 2
    StrCpy $9 $7 "" 2
    ${If} $8 == "F|"
    ${AndIf} $9 != ""
      ${GetParent} "$INSTDIR\$9" $R4
      CreateDirectory "$R4"
      Delete "$INSTDIR\$9"
      ClearErrors
      Rename "$INSTDIR\${STAGE}\$9" "$INSTDIR\$9"
      ${If} ${Errors}
        ; It could not be moved (what is there is held by something): copied over it instead, when that works.
        ClearErrors
        CopyFiles /SILENT "$INSTDIR\${STAGE}\$9" "$INSTDIR\$9"
        ${If} ${Errors}
          StrCpy $R5 "1"
        ${Else}
          Delete "$INSTDIR\${STAGE}\$9"
        ${EndIf}
      ${EndIf}
    ${EndIf}
  ${Loop}
  FileClose $6
  ${If} $R5 == "1"
    Return
  ${EndIf}

  ; The staging folders are empty now: removed deepest first, as the list has them, and never with what is in them.
  ClearErrors
  FileOpen $6 "$INSTDIR\${STAGE}\${FILE_LIST}" r
  ${IfNot} ${Errors}
    ${Do}
      ClearErrors
      FileRead $6 $7
      ${If} ${Errors}
        ${ExitDo}
      ${EndIf}
      ${TrimNewLines} "$7" $7
      StrCpy $8 $7 2
      StrCpy $9 $7 "" 2
      ${If} $8 == "D|"
      ${AndIf} $9 != ""
        RMDir "$INSTDIR\${STAGE}\$9"
      ${EndIf}
    ${Loop}
    FileClose $6
  ${EndIf}
  Delete "$INSTDIR\${FILE_LIST}"
  Rename "$INSTDIR\${STAGE}\${FILE_LIST}" "$INSTDIR\${FILE_LIST}"
  RMDir "$INSTDIR\${STAGE}"
FunctionEnd

; ── install ─────────────────────────────────────────────────────────────────────────────────────────────

Section "Galley" SecMain
  SectionIn RO
  Call WaitUntilFree

  ; A first install wants a new or empty folder, so Galley's files are never mixed into someone else's.
  ; A folder that already holds Galley (the marker written below) is updated: the old version's own files are
  ; removed by its list and nothing else is touched, whatever was put into the folder since. An install from
  ; before lists were kept has none: its files are simply replaced.
  ${If} ${FileExists} "$INSTDIR\${MARKER}"
    ; an update: the old files go further down, once the new ones are unpacked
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

  ; The folder is Galley's from here on: said first, so an install that is interrupted can be run again into it.
  CreateDirectory "$INSTDIR"
  FileOpen $3 "$INSTDIR\${MARKER}" w
  FileWrite $3 "${VERSION}"
  FileClose $3

  ; Unpacked beside the installed version. If this fails the installer stops here, and what is installed still works.
  SetOutPath "$INSTDIR\${STAGE}"
  File /r "${SOURCE}\*.*"
  SetOutPath "$INSTDIR"

  ; All of the new version is on the disk: the old files go, the new ones are moved into their place.
  Call RemoveInstalled
  Call MoveStaged
  ${If} $R5 == "1"
    SetErrorLevel 6
    ${IfNot} ${Silent}
      MessageBox MB_OK|MB_ICONEXCLAMATION "Some of Galley's files could not be put in place: another program is holding them. Close programs that use files in $INSTDIR (an editor, a terminal, an antivirus scan in progress) and run this installer again; it goes on where it stopped."
    ${EndIf}
    Abort
  ${EndIf}
  WriteUninstaller "$INSTDIR\Uninstall Galley.exe"

!ifndef TESTMODE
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
!endif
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

  ; Only what this install put here is removed. Anything else in the folder stays, and so does the folder then.
  ${If} ${FileExists} "$INSTDIR\${MARKER}"
    Call un.RemoveInstalled
    Delete "$INSTDIR\${MARKER}"
    Delete "$INSTDIR\Uninstall Galley.exe"
    RMDir "$INSTDIR" ; without /r: only when it is empty
  ${EndIf}

  ; The shortcut and the registry entries belong to the copy they name: removing an old copy from another
  ; folder must not unregister the one in use.
  ReadRegStr $0 HKCU "${APP_KEY}" "InstallDir"
  ${If} $0 == "$INSTDIR"
  ${OrIf} $0 == ""
    Delete "$SMPROGRAMS\${APP}.lnk"
    DeleteRegKey HKCU "${UNINSTALL_KEY}"
    DeleteRegKey HKCU "${APP_KEY}"
  ${EndIf}
SectionEnd
