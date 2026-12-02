Unicode true
SetCompressor /SOLID lzma
RequestExecutionLevel admin

!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "Sections.nsh"
!include "x64.nsh"

!cd "${__FILEDIR__}"
!ifndef VERSION
    !error "Pass /DVERSION=<version>."
!endif
!ifndef VERSION_QUAD
    !error "Pass /DVERSION_QUAD=<four-part file version>."
!endif

!define PRODUCT_KEY "Software\Fantec"
!define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\Fantec"
!define PACKAGE "..\artifacts\package\Fantec"
!define HELPER "Fantec.Setup.ps1"

Name "Fantec ${VERSION}"
OutFile "..\artifacts\Fantec-${VERSION}-setup.exe"
InstallDir "$PROGRAMFILES64\Fantec"
ShowInstDetails show
ShowUninstDetails show

!define MUI_ICON "..\assets\fantec.ico"
!define MUI_UNICON "..\assets\fantec.ico"
!define MUI_ABORTWARNING
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "..\LICENSE"
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_TEXT "Start Fantec"
!define MUI_FINISHPAGE_RUN_FUNCTION LaunchFantec
!define MUI_FINISHPAGE_LINK "PawnIO driver for hardware control"
!define MUI_FINISHPAGE_LINK_LOCATION "https://pawnio.eu/"
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

VIProductVersion "${VERSION_QUAD}"
VIFileVersion "${VERSION_QUAD}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "ProductName" "Fantec"
VIAddVersionKey /LANG=${LANG_ENGLISH} "CompanyName" "Fantec contributors"
VIAddVersionKey /LANG=${LANG_ENGLISH} "FileDescription" "Fantec Setup"
VIAddVersionKey /LANG=${LANG_ENGLISH} "LegalCopyright" "Fantec contributors"
VIAddVersionKey /LANG=${LANG_ENGLISH} "ProductVersion" "${VERSION}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "FileVersion" "${VERSION_QUAD}"

Var NoService
Var SetupDirectory

!macro SetupAction HELPER_PATH ACTION
    !if ${NSIS_PTR_SIZE} == 4
        ${DisableX64FSRedirection}
    !endif
    nsExec::ExecToLog '"$WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -Sta -ExecutionPolicy Bypass -File "${HELPER_PATH}" -Action "${ACTION}" -InstallDirectory "$INSTDIR"'
    !if ${NSIS_PTR_SIZE} == 4
        ${EnableX64FSRedirection}
    !endif
    Pop $0
!macroend

!macro RequireSuccess MESSAGE
    ${If} $0 != "0"
        MessageBox MB_OK|MB_ICONSTOP "${MESSAGE}$\r$\nSee the setup details for the Windows error." /SD IDOK
        SetErrorLevel 1
        Abort
    ${EndIf}
!macroend

Section "Fantec (required)" CoreSection
    SectionIn RO
    ; Use a private staging directory beneath Program Files for the elevated setup helper.
    ClearErrors
    GetTempFileName $SetupDirectory "$PROGRAMFILES64"
    ${If} ${Errors}
        StrCpy $SetupDirectory ""
        MessageBox MB_OK|MB_ICONSTOP "Could not stage the Fantec setup helper in Program Files." /SD IDOK
        SetErrorLevel 1
        Abort
    ${EndIf}
    Delete "$SetupDirectory"
    SetOutPath "$SetupDirectory"
    File /oname=${HELPER} "installer-helper.ps1"
    !insertmacro SetupAction "$SetupDirectory\${HELPER}" "Prepare"
    !insertmacro RequireSuccess "Could not stop the existing Fantec installation."

    SetOutPath "$INSTDIR"
    SetOverwrite on
    ClearErrors
    File /r "${PACKAGE}\*"
    File /oname=${HELPER} "installer-helper.ps1"
    WriteUninstaller "$INSTDIR\Uninstall.exe"
    ${If} ${Errors}
        MessageBox MB_OK|MB_ICONSTOP "Could not write the Fantec installation files." /SD IDOK
        SetErrorLevel 1
        Abort
    ${EndIf}
    Call CleanSetupHelper

    SetOutPath "$INSTDIR"
    CreateDirectory "$SMPROGRAMS\Fantec"
    CreateShortCut "$SMPROGRAMS\Fantec\Fantec.lnk" "$INSTDIR\Fantec.App.exe" "" "$INSTDIR\Fantec.App.exe" 0
    CreateShortCut "$SMPROGRAMS\Fantec\Fantec demo.lnk" "$INSTDIR\Fantec.App.exe" "--demo" "$INSTDIR\Fantec.App.exe" 0
    WriteRegStr HKLM "${PRODUCT_KEY}" "InstallDir" "$INSTDIR"

    ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
    IntFmt $0 "0x%08X" $0
    WriteRegDWORD HKLM "${UNINSTALL_KEY}" "EstimatedSize" $0
    WriteRegStr HKLM "${UNINSTALL_KEY}" "DisplayName" "Fantec"
    WriteRegStr HKLM "${UNINSTALL_KEY}" "DisplayVersion" "${VERSION}"
    WriteRegStr HKLM "${UNINSTALL_KEY}" "Publisher" "Fantec contributors"
    WriteRegStr HKLM "${UNINSTALL_KEY}" "DisplayIcon" "$INSTDIR\Fantec.App.exe,0"
    WriteRegStr HKLM "${UNINSTALL_KEY}" "InstallLocation" "$INSTDIR"
    WriteRegStr HKLM "${UNINSTALL_KEY}" "UninstallString" '$\"$INSTDIR\Uninstall.exe$\"'
    WriteRegStr HKLM "${UNINSTALL_KEY}" "QuietUninstallString" '$\"$INSTDIR\Uninstall.exe$\" /S'
    WriteRegDWORD HKLM "${UNINSTALL_KEY}" "NoModify" 1
    WriteRegDWORD HKLM "${UNINSTALL_KEY}" "NoRepair" 1

    ${If} $NoService == "1"
        !insertmacro SetupAction "$INSTDIR\${HELPER}" "RemoveService"
        !insertmacro RequireSuccess "Could not remove the existing Fantec service or tray startup entry."
    ${Else}
        !insertmacro SetupAction "$INSTDIR\${HELPER}" "Register"
        ${If} $0 == "2"
            DetailPrint "Fantec is installed, but its service could not start."
            MessageBox MB_OK|MB_ICONEXCLAMATION "Fantec is installed, but its service could not start.$\r$\nSee the setup details for the reason." /SD IDOK
        ${Else}
            !insertmacro RequireSuccess "Could not register the Fantec service."
        ${EndIf}
    ${EndIf}
SectionEnd

Section /o "Desktop shortcut" DesktopSection
    CreateShortCut "$DESKTOP\Fantec.lnk" "$INSTDIR\Fantec.App.exe" "" "$INSTDIR\Fantec.App.exe" 0
    WriteRegDWORD HKLM "${PRODUCT_KEY}" "DesktopShortcut" 1
SectionEnd

Section /o "Add the fantec command to machine PATH" PathSection
    !insertmacro SetupAction "$INSTDIR\${HELPER}" "AddPath"
    !insertmacro RequireSuccess "Could not update the machine PATH."
SectionEnd

Section "-Apply options"
    ${IfNot} ${SectionIsSelected} ${DesktopSection}
        ReadRegDWORD $0 HKLM "${PRODUCT_KEY}" "DesktopShortcut"
        ${If} $0 == 1
            Delete "$DESKTOP\Fantec.lnk"
            DeleteRegValue HKLM "${PRODUCT_KEY}" "DesktopShortcut"
        ${EndIf}
    ${EndIf}
    ${IfNot} ${SectionIsSelected} ${PathSection}
        ReadRegStr $0 HKLM "${PRODUCT_KEY}" "PathEntry"
        ${If} $0 == "$INSTDIR"
            !insertmacro SetupAction "$INSTDIR\${HELPER}" "RemovePath"
            !insertmacro RequireSuccess "Could not remove Fantec from the machine PATH."
        ${EndIf}
    ${EndIf}
SectionEnd

Function .onInit
    ${IfNot} ${IsNativeAMD64}
        MessageBox MB_OK|MB_ICONSTOP "Fantec requires an x64 version of Windows." /SD IDOK
        Abort
    ${EndIf}
    SetRegView 64
    ReadRegStr $0 HKLM "SOFTWARE\Microsoft\Windows NT\CurrentVersion" "CurrentBuildNumber"
    ${If} $0 < 17763
        MessageBox MB_OK|MB_ICONSTOP "Fantec requires Windows 10 version 1809 or later." /SD IDOK
        Abort
    ${EndIf}
    SetShellVarContext all
    StrCpy $INSTDIR "$PROGRAMFILES64\Fantec"
    StrCpy $NoService "0"
    ${GetParameters} $0
    ClearErrors
    ${GetOptions} "$0" "/NOSERVICE" $1
    ${IfNot} ${Errors}
    ${AndIf} $1 == ""
        StrCpy $NoService "1"
    ${EndIf}
    ReadRegDWORD $0 HKLM "${PRODUCT_KEY}" "DesktopShortcut"
    ${If} $0 == 1
        !insertmacro SelectSection ${DesktopSection}
    ${EndIf}
    ReadRegStr $0 HKLM "${PRODUCT_KEY}" "PathEntry"
    ${If} $0 == "$INSTDIR"
        !insertmacro SelectSection ${PathSection}
    ${EndIf}
FunctionEnd

Function CleanSetupHelper
    ${If} $SetupDirectory != ""
        SetOutPath "$PROGRAMFILES64"
        Delete "$SetupDirectory\${HELPER}"
        RMDir "$SetupDirectory"
        StrCpy $SetupDirectory ""
    ${EndIf}
FunctionEnd

Function .onInstFailed
    Call CleanSetupHelper
FunctionEnd

; The finish page offers Start Fantec (on by default). A silent install has no finish page, so it opens the window itself
; when a desktop session is there to open it in; from a service account there is none, and nothing is shown.
Function .onInstSuccess
    ${If} ${Silent}
        !insertmacro SetupAction "$INSTDIR\${HELPER}" "Launch"
    ${EndIf}
FunctionEnd

Function LaunchFantec
    !insertmacro SetupAction "$INSTDIR\${HELPER}" "Launch"
    ${If} $0 != "0"
        MessageBox MB_OK|MB_ICONINFORMATION "Open Fantec from the Windows Start menu to launch it in your desktop session."
    ${EndIf}
FunctionEnd

Function un.onInit
    SetRegView 64
    SetShellVarContext all
    ${If} $INSTDIR != "$PROGRAMFILES64\Fantec"
        MessageBox MB_OK|MB_ICONSTOP "Start the Fantec uninstaller from the installed directory." /SD IDOK
        Abort
    ${EndIf}
FunctionEnd

Section "Uninstall"
    !insertmacro SetupAction "$INSTDIR\${HELPER}" "Prepare"
    !insertmacro RequireSuccess "Could not stop the existing Fantec installation."
    !insertmacro SetupAction "$INSTDIR\${HELPER}" "RemoveService"
    !insertmacro RequireSuccess "Could not remove the Fantec service or tray startup entry."
    !insertmacro SetupAction "$INSTDIR\${HELPER}" "RemovePath"
    !insertmacro RequireSuccess "Could not remove Fantec from the machine PATH."

    IfSilent keep_settings
    MessageBox MB_YESNO|MB_ICONQUESTION|MB_DEFBUTTON2 "Delete the Fantec settings and profiles in ProgramData?" /SD IDNO IDNO keep_settings
    !insertmacro SetupAction "$INSTDIR\${HELPER}" "RemoveSettings"
    !insertmacro RequireSuccess "Could not remove the Fantec settings."
keep_settings:
    ReadRegDWORD $0 HKLM "${PRODUCT_KEY}" "DesktopShortcut"
    ${If} $0 == 1
        Delete "$DESKTOP\Fantec.lnk"
        DeleteRegValue HKLM "${PRODUCT_KEY}" "DesktopShortcut"
    ${EndIf}
    Delete "$SMPROGRAMS\Fantec\Fantec.lnk"
    Delete "$SMPROGRAMS\Fantec\Fantec demo.lnk"
    RMDir "$SMPROGRAMS\Fantec"
    SetOutPath "$PROGRAMFILES64"
    RMDir /r /REBOOTOK "$INSTDIR"
    DeleteRegKey HKLM "${UNINSTALL_KEY}"
    DeleteRegValue HKLM "${PRODUCT_KEY}" "InstallDir"
    DeleteRegKey /ifempty HKLM "${PRODUCT_KEY}"
SectionEnd
