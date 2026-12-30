/* Something for the reports to show: the same for every instance, with the instance's name where there is text, so that a report for
   some of the instances can be checked for the others */
SET NOCOUNT ON;
DECLARE @Now DATETIME2(0) = GETUTCDATE();
DECLARE @Minute TABLE(n INT PRIMARY KEY, t DATETIME2(0));
INSERT INTO @Minute SELECT TOP(50) ROW_NUMBER() OVER(ORDER BY (SELECT NULL)), DATEADD(mi, -ROW_NUMBER() OVER(ORDER BY (SELECT NULL)), @Now) FROM sys.all_objects;

INSERT INTO dbo.CPU(InstanceID,EventTime,SQLProcessCPU,SystemIdleCPU)
SELECT I.InstanceID, M.t, 20 + (M.n * 7 + I.InstanceID * 5) % 60, 10 FROM dbo.Instances I CROSS JOIN @Minute M;

INSERT INTO dbo.WaitType(WaitType,IsCriticalWait) SELECT V.w, V.c FROM (VALUES('LCK_M_X',0),('PAGEIOLATCH_SH',0),('RESOURCE_SEMAPHORE',1)) V(w,c) WHERE NOT EXISTS(SELECT 1 FROM dbo.WaitType T WHERE T.WaitType = V.w);
INSERT INTO dbo.Waits(InstanceID,SnapshotDate,WaitTypeID,waiting_tasks_count,wait_time_ms,signal_wait_time_ms,sample_ms_diff)
SELECT I.InstanceID, M.t, W.WaitTypeID, 10, 1000 * ((M.n + W.WaitTypeID) % 9), 50, 60000
FROM dbo.Instances I CROSS JOIN @Minute M JOIN dbo.WaitType W ON W.WaitType IN('LCK_M_X','PAGEIOLATCH_SH','RESOURCE_SEMAPHORE');

INSERT INTO dbo.DBIOStats(InstanceID,DatabaseID,Drive,FileID,SnapshotDate,num_of_reads,num_of_writes,num_of_bytes_read,num_of_bytes_written,io_stall_read_ms,io_stall_write_ms,sample_ms_diff,size_on_disk_bytes)
SELECT I.InstanceID, -1, '*', -1, M.t, 6000 + M.n * 100, 3000, 90000000, 40000000, 30000 + M.n * 900, 9000, 60000, 0 FROM dbo.Instances I CROSS JOIN @Minute M;

INSERT INTO dbo.Drives(InstanceID,Name,Capacity,FreeSpace,Label,IsActive)
SELECT I.InstanceID, V.d, 107374182400, V.f, 'Drive of ' + I.ConnectionID, 1 FROM dbo.Instances I CROSS JOIN (VALUES('C:\',53687091200),('D:\',4294967296)) V(d,f) WHERE I.EngineEdition <> 5;
INSERT INTO dbo.DriveSnapshot(SnapshotDate,DriveID,Capacity,FreeSpace) SELECT M.t, D.DriveID, D.Capacity, D.FreeSpace + M.n * CAST(100000000 AS BIGINT) FROM dbo.Drives D CROSS JOIN @Minute M;

INSERT INTO dbo.DBFiles(DatabaseID,file_id,data_space_id,name,filegroup_name,physical_name,type,size,space_used,max_size,growth,is_percent_growth,is_read_only,IsActive,state)
SELECT D.DatabaseID, V.f, V.f - 1, D.name + V.x, CASE WHEN V.f = 1 THEN 'PRIMARY' END, 'D:\Data\' + D.name + V.x, V.f - 1, 128000, 96000 + D.DatabaseID % 7 * 3000, -1, 8192, 0, 0, 1, 0
FROM dbo.Databases D CROSS JOIN (VALUES(1,'.mdf'),(2,'.ldf')) V(f,x);
UPDATE dbo.DBFiles SET data_space_id = 1 WHERE type = 0;
INSERT INTO dbo.DBFileSnapshot(SnapshotDate,FileID,Size,space_used) SELECT M.t, F.FileID, F.size, F.space_used - M.n * 100 FROM dbo.DBFiles F CROSS JOIN @Minute M WHERE M.n % 10 = 0;

INSERT INTO dbo.Jobs(InstanceID,job_id,name,enabled,description,category,owner,has_schedule,IsActive,LastFailed,StepLastFailed)
SELECT I.InstanceID, V.j, V.n + ' on ' + I.ConnectionID, 1, '', 'Maintenance', 'sa', 1, 1, V.f, V.f
FROM dbo.Instances I CROSS JOIN (VALUES(CAST('11111111-1111-1111-1111-111111111111' AS UNIQUEIDENTIFIER),'Nightly backup',CAST(NULL AS DATETIME2)),('22222222-2222-2222-2222-222222222222','Index maintenance',DATEADD(mi,-30,@Now))) V(j,n,f) WHERE I.EngineEdition <> 5;
INSERT INTO dbo.JobHistory(InstanceID,instance_id,job_id,step_id,step_name,sql_message_id,sql_severity,message,run_status,RunDateTime,RunDurationSec,retries_attempted)
SELECT J.InstanceID, M.n * 10 + S.s + CASE WHEN J.LastFailed IS NULL THEN 0 ELSE 1000 END, J.job_id, S.s, CASE S.s WHEN 0 THEN '(Job outcome)' ELSE CONCAT('Step ', S.s) END, 0, 0, 'Message of ' + J.name, CASE WHEN J.LastFailed IS NOT NULL AND M.n = 30 AND S.s IN(0,2) THEN 0 ELSE 1 END, M.t, 65 * (3 - S.s) + M.n, 0
FROM dbo.Jobs J JOIN @Minute M ON M.n % 10 = 0 CROSS JOIN (VALUES(0),(1),(2)) S(s);

INSERT INTO dbo.RunningQueriesSummary(InstanceID,SnapshotDateUTC,RunningQueries,BlockedQueries,BlockedQueriesWaitMs,MaxMemoryGrant,LongestRunningQueryMs,CriticalWaitCount,CriticalWaitTime,TempDBWaitCount,TempDBWaitTimeMs)
SELECT I.InstanceID, M.t, 5 + M.n % 6, M.n % 3, 4000 * (M.n % 3), 128, 90000, 0, 0, 0, 0 FROM dbo.Instances I CROSS JOIN @Minute M;
INSERT INTO dbo.RunningQueries(InstanceID,SnapshotDateUTC,session_id,command,status,wait_time,wait_type,blocking_session_id,cpu_time,logical_reads,reads,writes,login_name,host_name,database_id,program_name,start_time_utc,last_request_start_time_utc,sql_handle)
SELECT I.InstanceID, M.t, S.s, 'SELECT', 'suspended', 1500, 'LCK_M_S', CASE WHEN S.s = 60 THEN 0 ELSE 60 END, 900, 12000, 30, 0, 'app', 'host of ' + I.ConnectionID, 5, 'App', DATEADD(ss,-90,M.t), DATEADD(ss,-90,M.t), 0x0102
FROM dbo.Instances I JOIN @Minute M ON M.n <= 5 CROSS JOIN (VALUES(60),(61),(62)) S(s);
IF NOT EXISTS(SELECT 1 FROM dbo.QueryText WHERE sql_handle = 0x0102) INSERT INTO dbo.QueryText(sql_handle,dbid,text,SnapshotDate) VALUES(0x0102,5,N'SELECT * FROM dbo.Orders WHERE CustomerID = @CustomerID /* <b>not html</b> */',@Now);

INSERT INTO dbo.SlowQueries(InstanceID,DatabaseID,event_type,object_name,timestamp,duration,cpu_time,logical_reads,physical_reads,writes,username,text,client_hostname,client_app_name,result,Uniqueifier,session_id)
SELECT D.InstanceID, D.DatabaseID, 'rpc_completed', 'Order_Get', M.t, 1000000 * M.n, 400000 * M.n, 50000, 200, 3, 'app', 'EXEC dbo.Order_Get /* ' + I.ConnectionID + ' */', 'WEB01', 'App', '0 - OK', M.n, 60
FROM dbo.Databases D JOIN dbo.Instances I ON I.InstanceID = D.InstanceID JOIN @Minute M ON M.n % 5 = 0 WHERE D.database_id = 5;

IF NOT EXISTS(SELECT 1 FROM dbo.SysConfigOptions WHERE configuration_id = 1539)
	INSERT INTO dbo.SysConfigOptions(configuration_id,name,description,is_dynamic,is_advanced,default_value,minimum,maximum) VALUES(1539,'max degree of parallelism','maximum degree of parallelism',1,1,0,0,32767);
INSERT INTO dbo.SysConfig(InstanceID,configuration_id,value,value_in_use,ValidFrom) SELECT InstanceID, 1539, 4, 4, DATEADD(d,-9,@Now) FROM dbo.Instances WHERE EngineEdition <> 5;
INSERT INTO dbo.TraceFlags(InstanceID,TraceFlag,ValidFrom) SELECT InstanceID, 3226, DATEADD(d,-9,@Now) FROM dbo.Instances I WHERE EngineEdition <> 5 AND NOT EXISTS(SELECT 1 FROM dbo.TraceFlags T WHERE T.InstanceID = I.InstanceID AND T.TraceFlag = 3226);

INSERT INTO dbo.Backups(DatabaseID,type,backup_start_date,backup_finish_date,backup_size,compressed_backup_size,recovery_model,is_snapshot,is_copy_only)
SELECT D.DatabaseID, V.t, DATEADD(hh,-V.h,@Now), DATEADD(mi,10,DATEADD(hh,-V.h,@Now)), 5000000000, 1200000000, 'FULL', 0, 0 FROM dbo.Databases D CROSS JOIN (VALUES('D',20),('I',8),('L',1)) V(t,h);

INSERT INTO dbo.CollectionDates(InstanceID,Reference,SnapshotDate) SELECT I.InstanceID, V.r, DATEADD(mi,-V.m,@Now) FROM dbo.Instances I CROSS JOIN (VALUES('CPU',1),('Waits',400),('Drives',5000)) V(r,m) WHERE NOT EXISTS(SELECT 1 FROM dbo.CollectionDates C WHERE C.InstanceID = I.InstanceID AND C.Reference = V.r);
INSERT INTO dbo.CollectionErrorLog(ErrorDate,InstanceID,ErrorSource,ErrorMessage,ErrorContext) SELECT DATEADD(mi,-5,@Now), InstanceID, 'Drives', 'Unable to connect to ' + ConnectionID, 'Collect' FROM dbo.Instances;
INSERT INTO dbo.CustomChecks(InstanceID,Test,Context,Status,Info,SnapshotDate) SELECT I.InstanceID, 'Free licences', V.c, V.s, 'Checked on ' + I.ConnectionID, @Now FROM dbo.Instances I CROSS JOIN (VALUES('Orders',4),('Billing',1)) V(c,s);
INSERT INTO dbo.Alerts(InstanceID,id,name,message_id,severity,enabled,last_occurrence,occurrence_count,has_notification) SELECT InstanceID, 1, 'Severity 19 on ' + ConnectionID, 0, 19, 1, DATEADD(hh,-2,@Now), 3, 1 FROM dbo.Instances WHERE EngineEdition <> 5;

DECLARE @Counter INT = (SELECT CounterID FROM dbo.Counters WHERE object_name = 'Test' AND counter_name = 'Batch Requests/sec' AND instance_name = '');
IF @Counter IS NULL
BEGIN
	INSERT INTO dbo.Counters(object_name,counter_name,instance_name) VALUES('Test','Batch Requests/sec','');
	SET @Counter = SCOPE_IDENTITY();
END
INSERT INTO dbo.InstanceCounters(InstanceID,CounterID) SELECT InstanceID, @Counter FROM dbo.Instances;
INSERT INTO dbo.PerformanceCounters(InstanceID,CounterID,SnapshotDate,Value) SELECT I.InstanceID, @Counter, M.t, 100 + M.n * 3 + I.InstanceID FROM dbo.Instances I CROSS JOIN @Minute M;

INSERT INTO dbo.DBObjects(DatabaseID,ObjectType,object_id,SchemaName,ObjectName,IsActive) SELECT DatabaseID, 'P', 1001, 'dbo', 'Order_Get', 1 FROM dbo.Databases WHERE database_id = 5;
INSERT INTO dbo.ObjectExecutionStats(InstanceID,ObjectID,SnapshotDate,PeriodTime,total_worker_time,total_elapsed_time,total_logical_reads,total_logical_writes,total_physical_reads,execution_count,IsCompile)
SELECT D.InstanceID, O.ObjectID, M.t, 60000000, 5000000 + M.n * 90000, 9000000, 120000, 40, 900, 300, 0 FROM dbo.DBObjects O JOIN dbo.Databases D ON D.DatabaseID = O.DatabaseID CROSS JOIN @Minute M WHERE O.ObjectName = 'Order_Get';

INSERT INTO dbo.MemoryClerkType(MemoryClerkType) SELECT V.c FROM (VALUES('MEMORYCLERK_SQLBUFFERPOOL'),('CACHESTORE_SQLCP')) V(c) WHERE NOT EXISTS(SELECT 1 FROM dbo.MemoryClerkType T WHERE T.MemoryClerkType = V.c);
INSERT INTO dbo.MemoryUsage(InstanceID,SnapshotDate,MemoryClerkTypeID,pages_kb,virtual_memory_reserved_kb,virtual_memory_committed_kb,awe_allocated_kb,shared_memory_reserved_kb,shared_memory_committed_kb)
SELECT I.InstanceID, M.t, T.MemoryClerkTypeID, 4000000 / T.MemoryClerkTypeID + M.n * 1000, 0, 0, 0, 0, 0 FROM dbo.Instances I CROSS JOIN @Minute M JOIN dbo.MemoryClerkType T ON T.MemoryClerkType IN('MEMORYCLERK_SQLBUFFERPOOL','CACHESTORE_SQLCP');
