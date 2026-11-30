# SPDX-License-Identifier: MIT
# Read-only Shell handler enumeration. No invocation or default-setting methods are defined.
param([Parameter(Mandatory=$true)][string]$Report)
$ErrorActionPreference='Stop'
if(![IO.Path]::GetPathRoot([IO.Path]::GetFullPath($Report)).Equals('E:\',[StringComparison]::OrdinalIgnoreCase)){throw 'Report must stay on E:.'}
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
namespace Unfolva {
 public static class HandlerObservation {
  [ComImport,Guid("f04061ac-1659-4a3f-a954-775aa57fc083"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  private interface Handler {
   [PreserveSig]int GetName(out IntPtr value);
   [PreserveSig]int GetUIName(out IntPtr value);
   [PreserveSig]int GetIconLocation(out IntPtr value,out int index);
   [PreserveSig]int IsRecommended();
  }
  [ComImport,Guid("973810ae-9599-4b88-9e4d-6ee98c9552da"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  private interface Enumerator {
   [PreserveSig]int Next(uint count,[MarshalAs(UnmanagedType.Interface)]out Handler handler,out uint fetched);
  }
  [DllImport("shell32.dll",CharSet=CharSet.Unicode)] private static extern int SHAssocEnumHandlers(string extension,uint filter,out Enumerator enumerator);
  public sealed class Row { public string Executable {get;set;} public string Name {get;set;} public bool Recommended {get;set;} }
  public static Row[] Query(string extension) {
   Enumerator enumerator; Marshal.ThrowExceptionForHR(SHAssocEnumHandlers(extension,0,out enumerator));
   var rows=new List<Row>();
   try {
    for(int i=0;i<256;i++) {
     Handler handler; uint fetched; int status=enumerator.Next(1,out handler,out fetched);
     if(status<0)Marshal.ThrowExceptionForHR(status);
     if(fetched==0||handler==null)break;
     IntPtr name=IntPtr.Zero,uiName=IntPtr.Zero;
     try {handler.GetName(out name);handler.GetUIName(out uiName); rows.Add(new Row{Executable=Marshal.PtrToStringUni(name)??"",Name=Marshal.PtrToStringUni(uiName)??"",Recommended=handler.IsRecommended()==0});}
     finally {if(name!=IntPtr.Zero)Marshal.FreeCoTaskMem(name);if(uiName!=IntPtr.Zero)Marshal.FreeCoTaskMem(uiName);Marshal.ReleaseComObject(handler);}
    }
   } finally {Marshal.ReleaseComObject(enumerator);}
   return rows.ToArray();
  }
 }
}
'@
$rows=foreach($extension in @('.zip','.7z','.rar')){$handlers=@([Unfolva.HandlerObservation]::Query($extension));$ours=@($handlers|Where-Object{$_.Name -match 'UNFOLVA|启匣' -or $_.Executable -match 'Ideorin.Archiver|Unfolva.Open'});[pscustomobject]@{extension=$extension;unfolva=$ours;handlerCount=$handlers.Count;handlers=$handlers}}
[ordered]@{recordedAt=(Get-Date).ToString('o');scope='Read-only SHAssocEnumHandlers enumeration; no application invocation, Windows selection or default writes';results=@($rows)}|ConvertTo-Json -Depth 7|Set-Content -LiteralPath $Report -Encoding utf8
$rows|Select-Object extension,handlerCount,unfolva|ConvertTo-Json -Depth 5
