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
  DeleteRegValue HKCU "Software\Classes\.zip\OpenWithProgids" "Unfolva.Public.Archive"
  DeleteRegValue HKCU "Software\Classes\.7z\OpenWithProgids" "Unfolva.Public.Archive"
  DeleteRegValue HKCU "Software\Classes\.rar\OpenWithProgids" "Unfolva.Public.Archive"
  DeleteRegValue HKCU "Software\Classes\.tar\OpenWithProgids" "Unfolva.Public.Archive"
  DeleteRegValue HKCU "Software\Classes\.gz\OpenWithProgids" "Unfolva.Public.Archive"
  DeleteRegValue HKCU "Software\Classes\.tgz\OpenWithProgids" "Unfolva.Public.Archive"
  DeleteRegValue HKCU "Software\Classes\.bz2\OpenWithProgids" "Unfolva.Public.Archive"
  DeleteRegValue HKCU "Software\Classes\.tbz\OpenWithProgids" "Unfolva.Public.Archive"
  DeleteRegValue HKCU "Software\Classes\.tbz2\OpenWithProgids" "Unfolva.Public.Archive"
  DeleteRegValue HKCU "Software\Classes\.xz\OpenWithProgids" "Unfolva.Public.Archive"
  DeleteRegValue HKCU "Software\Classes\.txz\OpenWithProgids" "Unfolva.Public.Archive"
  DeleteRegValue HKCU "Software\Classes\.zst\OpenWithProgids" "Unfolva.Public.Archive"
  DeleteRegValue HKCU "Software\Classes\.zstd\OpenWithProgids" "Unfolva.Public.Archive"
  DeleteRegValue HKCU "Software\Classes\.tzst\OpenWithProgids" "Unfolva.Public.Archive"
  DeleteRegValue HKCU "Software\Classes\.001\OpenWithProgids" "Unfolva.Public.Archive"
  DeleteRegValue HKCU "Software\Classes\.r00\OpenWithProgids" "Unfolva.Public.Archive"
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
