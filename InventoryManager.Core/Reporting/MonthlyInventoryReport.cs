using System.Security.Principal;
using System.Text.Json;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Reporting;

public static class MonthlyInventoryReport
{
    public const string SharedRunner=@"\\fileserver.example.test\IT-Apps\InventoryApp\MonthlyReportRunner\InventoryManager.App.exe";
    public static string TaskName=>"InventoryManager Monthly Export "+WindowsIdentity.GetCurrent().User!.Value;
    public static string LocalFolder=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"InventoryManagerNet","Reports");
    public static string Run(string inventoryPath,bool scheduled,string? firstMonth=null)
    {
        Directory.CreateDirectory(LocalFolder);
        using var gate=new FileStream(Path.Combine(LocalFolder,"export.runlock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        var eastern=TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow,"Eastern Standard Time");
        var period=new DateTime(eastern.Year,eastern.Month,1);
        if(eastern.DateTime<period.AddHours(9))period=period.AddMonths(-1);
        var month=period.ToString("yyyy-MM");
        var statePath=Path.Combine(LocalFolder,"completed-month.txt");
        if(scheduled && (string.CompareOrdinal(month,firstMonth)<0 || File.Exists(statePath)&&string.CompareOrdinal(File.ReadAllText(statePath).Trim(),month)>=0))return "No monthly export is due.";
        var output=Path.Combine(InventoryWorkbookExporter.DownloadsDirectory(),scheduled?$"Inventory_Full_{month}.xlsx":$"Inventory_Full_{eastern:yyyy-MM-dd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}.xlsx");
        var logDir=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inventoryPath))!,"Logs","Reports");
        Directory.CreateDirectory(logDir);
        var actor=WindowsIdentity.GetCurrent().Name;
        var audit=new SecurityEventLog(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inventoryPath))!,"security-events.jsonl"));
        void Log(string status,string detail){
            var line=JsonSerializer.Serialize(new{AtUtc=DateTimeOffset.UtcNow,Actor=actor,Machine=Environment.MachineName,Period=month,Scheduled=scheduled,Status=status,Detail=detail});
            File.AppendAllText(Path.Combine(logDir,$"InventoryReports_{eastern:yyyy-MM}.jsonl"),line+Environment.NewLine);
        }
        try
        {
            audit.RecordRequired(SecurityEventType.InventoryReportRequested,SecuritySeverity.Info,actor,output,"Full saved inventory/accessories Excel snapshot requested.");
            Log("Started",output);
            if(File.Exists(output))throw new IOException("A monthly workbook already exists at "+output+". It has not been overwritten. Use Export now for another snapshot.");
            InventoryWorkbookExporter.Export(inventoryPath,output);
            Log("Succeeded",output);
            audit.RecordRequired(SecurityEventType.InventoryReportCompleted,SecuritySeverity.Info,actor,output,"Full saved inventory/accessories workbook exported.");
            if(scheduled){var temp=statePath+".tmp";File.WriteAllText(temp,month);File.Move(temp,statePath,true);}
            return output;
        }
        catch(Exception ex)
        {
            try{Log("Failed",ex.Message);audit.RecordRequired(SecurityEventType.InventoryReportFailed,SecuritySeverity.Warning,actor,output,ex.Message);}catch(IOException){}
            throw;
        }
    }
    public static void Register(string inventoryPath)
    {
        if(TimeZoneInfo.Local.Id!="Eastern Standard Time")throw new InvalidOperationException("This PC must use Eastern Time for the 9:00 AM Eastern monthly schedule.");
        if(!File.Exists(SharedRunner))throw new IOException("The shared report runner is not available. Connect to the Contoso network and try again.");
        var now=TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow,"Eastern Standard Time");
        var next=new DateTime(now.Year,now.Month,1,9,0,0);if(next<=now.DateTime)next=next.AddMonths(1);
        var sid=WindowsIdentity.GetCurrent().User!.Value;
        string Escape(string s)=>System.Security.SecurityElement.Escape(s)!;
        var months=string.Concat(new[]{"January","February","March","April","May","June","July","August","September","October","November","December"}.Select(m=>$"<{m}/>"));
        var args=$"--monthly-inventory-export --scheduled --first-month {next:yyyy-MM} --inventory-file \"{Path.GetFullPath(inventoryPath)}\"";
        var xml=$"""
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo><Description>Full inventory Excel workbook to this Windows user's Downloads. First of each month at 9 AM Eastern. No AD/cloud changes or saved passwords.</Description></RegistrationInfo>
          <Triggers>
            <CalendarTrigger><StartBoundary>{next:yyyy-MM-ddTHH:mm:ss}</StartBoundary><Enabled>true</Enabled><ScheduleByMonth><DaysOfMonth><Day>1</Day></DaysOfMonth><Months>{months}</Months></ScheduleByMonth></CalendarTrigger>
            <LogonTrigger><Enabled>true</Enabled><Delay>PT2M</Delay><UserId>{sid}</UserId></LogonTrigger>
          </Triggers>
          <Principals><Principal id="Operator"><UserId>{sid}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
          <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><StartWhenAvailable>true</StartWhenAvailable><RunOnlyIfNetworkAvailable>true</RunOnlyIfNetworkAvailable><Enabled>true</Enabled><Hidden>false</Hidden><ExecutionTimeLimit>PT10M</ExecutionTimeLimit><RestartOnFailure><Interval>PT30M</Interval><Count>3</Count></RestartOnFailure></Settings>
          <Actions Context="Operator"><Exec><Command>{Escape(SharedRunner)}</Command><Arguments>{Escape(args)}</Arguments></Exec></Actions>
        </Task>
        """;
        dynamic service=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        try{service.Connect();dynamic root=service.GetFolder("\\");try{root.RegisterTask(TaskName,xml,6,sid,null,3,null);}finally{MarshalRelease(root);}}
        finally{MarshalRelease(service);}
    }
    public static void Remove()
    {
        dynamic service=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        try{service.Connect();dynamic root=service.GetFolder("\\");try{root.DeleteTask(TaskName,0);}finally{MarshalRelease(root);}}
        finally{MarshalRelease(service);}
    }
    public static string Status()
    {
        dynamic service=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        try{service.Connect();dynamic root=service.GetFolder("\\");try{dynamic task=root.GetTask(TaskName);try{return $"Enabled: {task.Enabled}; next run: {task.NextRunTime}; last result: {task.LastTaskResult}";}finally{MarshalRelease(task);}}finally{MarshalRelease(root);}}
        catch(System.Runtime.InteropServices.COMException ex) when(unchecked((uint)ex.HResult)==0x80070002){return "Monthly export is not enabled for this Windows user on this PC.";}
        finally{MarshalRelease(service);}
    }
    private static void MarshalRelease(object value){if(System.Runtime.InteropServices.Marshal.IsComObject(value))System.Runtime.InteropServices.Marshal.FinalReleaseComObject(value);}
}
