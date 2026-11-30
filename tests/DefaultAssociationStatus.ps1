# SPDX-License-Identifier: MIT
# Observation only: no default-setting or UserChoice write APIs are defined.
param([Parameter(Mandatory=$true)][string]$Report)
$ErrorActionPreference='Stop'
if(![IO.Path]::GetPathRoot([IO.Path]::GetFullPath($Report)).Equals('E:\',[StringComparison]::OrdinalIgnoreCase)){throw 'Report must stay on E:.'}
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
if(!('Unfolva.DefaultObservationV3' -as [type])){
 Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
namespace Unfolva {
 public static class DefaultObservationV3 {
  [DllImport("shlwapi.dll",CharSet=CharSet.Unicode)] private static extern int AssocQueryString(uint flags,int kind,string association,string extra,StringBuilder output,ref uint length);
  public static string Resolve(string association,int kind) {
   uint length=0;int code=AssocQueryString(0,kind,association,"open",null,ref length);
   if(code<0)Marshal.ThrowExceptionForHR(code);
   if(length==0)return "";
   var text=new StringBuilder((int)length);code=AssocQueryString(0,kind,association,"open",text,ref length);
   if(code<0)Marshal.ThrowExceptionForHR(code);
   return text.ToString();
  }
  [ComImport, Guid("4e530b0a-e611-4c77-a3ac-9031d022281b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  private interface IRegistration {
   [PreserveSig] int QueryCurrentDefault([MarshalAs(UnmanagedType.LPWStr)] string extension, int type, int level, out IntPtr association);
  }
  public static string Query(string extension,int level) {
   object instance=Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("591209c7-767b-42b2-9fba-44ee4615f2c7")));
   IntPtr value=IntPtr.Zero;
   try {
    int status=((IRegistration)instance).QueryCurrentDefault(extension,0,level,out value);
    if(status<0) Marshal.ThrowExceptionForHR(status);
    return Marshal.PtrToStringUni(value) ?? "";
   } finally { if(value!=IntPtr.Zero)Marshal.FreeCoTaskMem(value); Marshal.FinalReleaseComObject(instance); }
  }
 }
}
'@
}
$rows=foreach($extension in @('.zip','.7z','.rar')){
 try{$progId=[Unfolva.DefaultObservationV3]::Query($extension,1);$errorCode=$null;$message=$null}catch{$progId=$null;$failure=$_.Exception;while($failure.InnerException){$failure=$failure.InnerException};$errorCode=('{0:X8}' -f $failure.HResult);$message=$failure.Message}
 try{$userProgId=[Unfolva.DefaultObservationV3]::Query($extension,2);$userError=$null}catch{$userProgId=$null;$failure=$_.Exception;while($failure.InnerException){$failure=$failure.InnerException};$userError=('{0:X8}' -f $failure.HResult)}
 $userClassExists=$false
 if($userProgId){$userClass=[Microsoft.Win32.Registry]::ClassesRoot.OpenSubKey($userProgId);try{$userClassExists=$null -ne $userClass}finally{if($userClass){$userClass.Dispose()}}}
 try{$resolvedCommand=[Unfolva.DefaultObservationV3]::Resolve($extension,1);$resolvedExecutable=[Unfolva.DefaultObservationV3]::Resolve($extension,2);$resolveError=$null}catch{$resolvedCommand=$null;$resolvedExecutable=$null;$resolveError=$_.Exception.Message}
 $commandResolvesToUnfolva=$resolvedExecutable -and $resolvedExecutable.Equals('E:\Codex\Programs\UNFOLVA\Ideorin.Archiver.exe',[StringComparison]::OrdinalIgnoreCase)
 [pscustomobject]@{extension=$extension;effectiveProgId=$progId;userProgId=$userProgId;userClassExists=$userClassExists;hasDanglingUserSelection=[bool]($userProgId -and !$userClassExists);userQueryError=$userError;isStandardProgId=($progId -eq 'Unfolva.Archive');resolvedCommand=$resolvedCommand;resolvedExecutable=$resolvedExecutable;commandResolvesToUnfolva=[bool]$commandResolvesToUnfolva;isStandardUnfolva=($progId -eq 'Unfolva.Archive' -and $commandResolvesToUnfolva);queryError=$errorCode;queryMessage=$message;resolveError=$resolveError}
}
$commandKey=[Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Classes\Unfolva.Archive\shell\open\command')
try{$command=if($commandKey){$commandKey.GetValue('')}}finally{if($commandKey){$commandKey.Dispose()}}
$result=[ordered]@{schemaVersion=3;recordedAt=(Get-Date).ToString('o');scope='Read-only USER and EFFECTIVE observations in the CALLER registry view only. Packaged/tool launch contexts can see private registrations that real Explorer cannot. No query replaces actual system selection and double-click acceptance.';desktopContextIndependentlyVerified=$false;actualDoubleClickVerified=$false;api='IApplicationAssociationRegistration.QueryCurrentDefault(AL_USER, AL_EFFECTIVE) and AssocQueryStringW';documentation='https://learn.microsoft.com/windows/apps/develop/windows-integration/default-apps-platform';commandDocumentation='https://learn.microsoft.com/windows/win32/api/shlwapi/nf-shlwapi-assocquerystringw';standardOpenCommand=$command;defaults=@($rows);allStandardUnfolva=(@($rows|Where-Object{!$_.isStandardUnfolva}).Count -eq 0)}
$result|ConvertTo-Json -Depth 5|Set-Content -LiteralPath $Report -Encoding utf8
$result|ConvertTo-Json -Depth 5
