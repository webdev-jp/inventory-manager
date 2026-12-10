$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue';$WarningPreference='SilentlyContinue'
try {
 $request=[Console]::In.ReadToEnd()|ConvertFrom-Json
 Import-Module (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1')
 $secret=ConvertTo-SecureString $request.Password -AsPlainText -Force
 $credential=New-Object Management.Automation.PSCredential($request.Username,$secret);$request.Password=$null
 $options=New-PSSessionOption -OpenTimeout 10000 -OperationTimeout 15000 -CancelTimeout 3000
 $result=Invoke-Command -ComputerName $request.Device -Credential $credential -Authentication Kerberos -SessionOption $options -ArgumentList $request.Sid,($request.Device.Split('.')[0]) -ScriptBlock {
  param($targetSid,$expectedComputer)
  $ErrorActionPreference='Stop'
  if($env:COMPUTERNAME -ine $expectedComputer){throw 'Computer identity mismatch'}
  if(-not ('InventoryNameLogoff' -as [type])){Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
public static class InventoryNameLogoff {
 [StructLayout(LayoutKind.Sequential)] public struct Session { public int Id;public IntPtr Station;public int State; }
 [DllImport("wtsapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool WTSEnumerateSessions(IntPtr server,int reserved,int version,out IntPtr sessions,out int count);
 [DllImport("wtsapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool WTSQuerySessionInformation(IntPtr server,int id,int kind,out IntPtr value,out int bytes);
 [DllImport("wtsapi32.dll")]static extern void WTSFreeMemory(IntPtr value);
 [DllImport("wtsapi32.dll",SetLastError=true)]public static extern bool WTSLogoffSession(IntPtr server,int id,bool wait);
 static string Value(int id,int kind) {IntPtr ptr;int bytes;if(!WTSQuerySessionInformation(IntPtr.Zero,id,kind,out ptr,out bytes))throw new Win32Exception();try{return Marshal.PtrToStringUni(ptr)??"";}finally{WTSFreeMemory(ptr);}}
 public static int[] Find(string sid) {
  IntPtr ptr;int count;if(!WTSEnumerateSessions(IntPtr.Zero,0,1,out ptr,out count))throw new Win32Exception();
  try{var found=new List<int>();for(int i=0;i<count;i++){var item=(Session)Marshal.PtrToStructure(IntPtr.Add(ptr,i*Marshal.SizeOf(typeof(Session))),typeof(Session));if(item.Id==0)continue;var name=Value(item.Id,5);if(name.Length==0)continue;var domain=Value(item.Id,7);var actual=((SecurityIdentifier)new NTAccount(domain,name).Translate(typeof(SecurityIdentifier))).Value;if(actual==sid)found.Add(item.Id);}return found.ToArray();}finally{WTSFreeMemory(ptr);}
 }
}
'@
  }
  $sessions=@([InventoryNameLogoff]::Find($targetSid))
  foreach($session in $sessions){if(-not [InventoryNameLogoff]::WTSLogoffSession([IntPtr]::Zero,$session,$false)){throw 'Logoff denied'}}
  $state='NoSessions'
  if($sessions.Count){$state='Requested';$until=[datetime]::UtcNow.AddSeconds(10);do{Start-Sleep -Milliseconds 300;if(@([InventoryNameLogoff]::Find($targetSid)).Count -eq 0){$state='SignedOut';break}}while([datetime]::UtcNow -lt $until)}
  [pscustomobject]@{State=$state;Sessions=$sessions.Count}
 }
 [Console]::Out.Write((@{Device=[string]$request.Device;State=[string]$result.State;Sessions=[int]$result.Sessions}|ConvertTo-Json -Compress))
 $credential=$null;$secret.Dispose()
}catch{[Console]::Out.Write('{"State":"Unconfirmed"}');exit 1}
