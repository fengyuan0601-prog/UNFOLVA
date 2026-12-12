!macro RemoveOwned KEY
  ReadRegStr $0 HKCU "${KEY}" "UnfolvaOwner"
  ${If} $0 == $INSTDIR
    DeleteRegKey HKCU "${KEY}"
  ${EndIf}
!macroend
!insertmacro RemoveOwned "Software\Classes\Applications\Unfolva.Public.exe"
!insertmacro RemoveOwned "Software\Classes\CLSID\{68BFE7C6-5D93-45DF-9DA9-A294341974B5}"
!insertmacro RemoveOwned "Software\Classes\*\shell\UnfolvaPublic"
!insertmacro RemoveOwned "Software\Classes\Directory\shell\UnfolvaPublic"
ReadRegStr $0 HKCU "Software\Classes\Unfolva.Public.Archive" "UnfolvaOwner"
${If} $0 == $INSTDIR
  ; The list is generated at build time from ArchiveFormats.Extensions.
  !include "${OPEN_WITH_EXTENSIONS}"
  DeleteRegKey HKCU "Software\Classes\Unfolva.Public.Archive"
${EndIf}
ReadRegStr $0 HKCU "Software\IDEORIN\UnfolvaPublic\Capabilities" "UnfolvaOwner"
${If} $0 == $INSTDIR
  ReadRegStr $1 HKCU "Software\RegisteredApplications" "启匣 UNFOLVA 公开版"
  ${If} $1 == "Software\IDEORIN\UnfolvaPublic\Capabilities"
    DeleteRegValue HKCU "Software\RegisteredApplications" "启匣 UNFOLVA 公开版"
  ${EndIf}
  DeleteRegKey HKCU "Software\IDEORIN\UnfolvaPublic\Capabilities"
${EndIf}
System::Call "shell32::SHChangeNotify(i 0x08000000, i 0, p 0, p 0)"
