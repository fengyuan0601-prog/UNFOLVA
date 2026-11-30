# SPDX-License-Identifier: MIT
# Ask Windows to parse the actual embedded startup manifest without running the app.
param([Parameter(Mandatory=$true)][string]$Executable)
$ErrorActionPreference='Stop'
$path=[IO.Path]::GetFullPath($Executable)
if(!(Test-Path -LiteralPath $path -PathType Leaf)){throw 'Application executable is missing.'}
if(!('Unfolva.ManifestValidation' -as [type])) {
 Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace Unfolva {
 public static class ManifestValidation {
  [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
  private struct Context {
   public uint Size, Flags;
   [MarshalAs(UnmanagedType.LPWStr)] public string Source;
   public ushort Architecture, Language;
   public IntPtr AssemblyDirectory, ResourceName, ApplicationName, Module;
  }
  [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
  private static extern IntPtr CreateActCtxW(ref Context context);
  [DllImport("kernel32.dll")] private static extern void ReleaseActCtx(IntPtr handle);
  public static int Check(string executable) {
   var context=new Context {Size=(uint)Marshal.SizeOf<Context>(),Flags=8,Source=executable,ResourceName=(IntPtr)1};
   var handle=CreateActCtxW(ref context);
   if(handle==new IntPtr(-1)) return Marshal.GetLastWin32Error();
   ReleaseActCtx(handle); return 0;
  }
 }
}
'@
}
$errorCode=[Unfolva.ManifestValidation]::Check($path)
if($errorCode){throw "Windows rejected the embedded application manifest (Win32 $errorCode). Do not deploy this executable."}
Write-Output 'Windows accepted the embedded startup manifest.'
