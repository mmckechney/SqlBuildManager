/*
Deployment script for SampleTenantStore

Sanitized synthetic regression fixture; not a deployment script.
All application identifiers and data are fictional. Structure follows
a generated DacFx script to reproduce multi-target cleaning behavior.
*/

GO
SET ANSI_NULLS, ANSI_PADDING, ANSI_WARNINGS, ARITHABORT, CONCAT_NULL_YIELDS_NULL, QUOTED_IDENTIFIER ON;

SET NUMERIC_ROUNDABORT OFF;


GO
:setvar DatabaseName "SampleTenantStore"
:setvar DefaultFilePrefix "SampleTenantStore"
:setvar DefaultDataPath ""
:setvar DefaultLogPath ""

GO
:on error exit
GO
/*
Detect SQLCMD mode and disable script execution if SQLCMD mode is not supported.
To re-enable the script after enabling SQLCMD mode, execute the following:
SET NOEXEC OFF;
*/
:setvar __IsSqlCmdEnabled "True"
GO
IF N'$(__IsSqlCmdEnabled)' NOT LIKE N'True'
    BEGIN
        PRINT N'SQLCMD mode must be enabled to successfully execute this script.';
        SET NOEXEC ON;
    END


GO
/* Please run the below section of statements against the database name that the above [$(DatabaseName)] variable is assigned to. */
IF EXISTS (SELECT 1
           FROM   [sys].[databases]
           WHERE  [name] = N'$(DatabaseName)')
    BEGIN
        ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 8;
    END


GO
IF EXISTS (SELECT 1
           FROM   [sys].[databases]
           WHERE  [name] = N'$(DatabaseName)')
    BEGIN
        ALTER DATABASE [$(DatabaseName)]
            SET TEMPORAL_HISTORY_RETENTION ON
            WITH ROLLBACK IMMEDIATE;
    END


GO
PRINT N'Synthetic deployment message 07.';


GO
PRINT N'Synthetic deployment message 08.';


GO
PRINT N'Synthetic deployment message 09.';


GO
PRINT N'Synthetic deployment message 10.';


GO
DROP INDEX [IX_vSampleAccountLinks_ExternalKey]
    ON [dbo].[vSampleAccountLinks];


GO
PRINT N'Synthetic deployment message 11.';


GO
ALTER TABLE [dbo].[TaskSubscriptions] DROP CONSTRAINT [DF_TaskSubscriptions_PlanCode];


GO
PRINT N'Synthetic deployment message 12.';


GO
ALTER TABLE [dbo].[AccountReferenceMap] DROP CONSTRAINT [UQ_AccountCode];


GO
/* Please run the below section of statements against 'master' database. */
PRINT N'Synthetic deployment message 13.';


GO
CREATE LOGIN [SampleWorkerLogin]
    WITH PASSWORD = N'FixtureOnly-NotARealPassword-000!';


GO
/* Please run the below section of statements against the database name that the above [$(DatabaseName)] variable is assigned to. */
PRINT N'Synthetic deployment message 14.';


GO
ALTER TABLE [dbo].[TaskSubscriptions] ALTER COLUMN [PlanCode] BIGINT NOT NULL;


GO
PRINT N'Synthetic deployment message 15.';


GO
ALTER TABLE [dbo].[TaskSubscriptions]
    ADD CONSTRAINT [DF_TaskSubscriptions_PlanCode] DEFAULT ((0)) FOR [PlanCode];


GO
-- Synthetic fixture note 006.

IF OBJECT_ID(N'dbo.__SampleMigrationLog') IS NULL
BEGIN
    CREATE TABLE [dbo].[__SampleMigrationLog] (MigrationKey UNIQUEIDENTIFIER NOT NULL PRIMARY KEY)
    EXEC sp_addextendedproperty N'microsoft_database_tools_support', N'synthetic migration log', N'schema', N'dbo', N'table', N'__SampleMigrationLog'
END
GO
IF NOT EXISTS (SELECT MigrationKey FROM [dbo].[__SampleMigrationLog] WHERE MigrationKey = '00000000-0000-4000-8000-000000000001')
INSERT INTO [dbo].[__SampleMigrationLog] (MigrationKey) values ('00000000-0000-4000-8000-000000000001')
IF NOT EXISTS (SELECT MigrationKey FROM [dbo].[__SampleMigrationLog] WHERE MigrationKey = '00000000-0000-4000-8000-000000000002')
INSERT INTO [dbo].[__SampleMigrationLog] (MigrationKey) values ('00000000-0000-4000-8000-000000000002')
IF NOT EXISTS (SELECT MigrationKey FROM [dbo].[__SampleMigrationLog] WHERE MigrationKey = '00000000-0000-4000-8000-000000000003')
INSERT INTO [dbo].[__SampleMigrationLog] (MigrationKey) values ('00000000-0000-4000-8000-000000000003')
IF NOT EXISTS (SELECT MigrationKey FROM [dbo].[__SampleMigrationLog] WHERE MigrationKey = '00000000-0000-4000-8000-000000000004')
INSERT INTO [dbo].[__SampleMigrationLog] (MigrationKey) values ('00000000-0000-4000-8000-000000000004')
IF NOT EXISTS (SELECT MigrationKey FROM [dbo].[__SampleMigrationLog] WHERE MigrationKey = '00000000-0000-4000-8000-000000000005')
INSERT INTO [dbo].[__SampleMigrationLog] (MigrationKey) values ('00000000-0000-4000-8000-000000000005')
IF NOT EXISTS (SELECT MigrationKey FROM [dbo].[__SampleMigrationLog] WHERE MigrationKey = '00000000-0000-4000-8000-000000000006')
INSERT INTO [dbo].[__SampleMigrationLog] (MigrationKey) values ('00000000-0000-4000-8000-000000000006')
IF NOT EXISTS (SELECT MigrationKey FROM [dbo].[__SampleMigrationLog] WHERE MigrationKey = '00000000-0000-4000-8000-000000000007')
INSERT INTO [dbo].[__SampleMigrationLog] (MigrationKey) values ('00000000-0000-4000-8000-000000000007')
IF NOT EXISTS (SELECT MigrationKey FROM [dbo].[__SampleMigrationLog] WHERE MigrationKey = '00000000-0000-4000-8000-000000000008')
INSERT INTO [dbo].[__SampleMigrationLog] (MigrationKey) values ('00000000-0000-4000-8000-000000000008')
IF NOT EXISTS (SELECT MigrationKey FROM [dbo].[__SampleMigrationLog] WHERE MigrationKey = '00000000-0000-4000-8000-000000000009')
INSERT INTO [dbo].[__SampleMigrationLog] (MigrationKey) values ('00000000-0000-4000-8000-000000000009')

GO

GO
/*
Post-Deployment Script Template
Synthetic application updates; no external includes are needed.
Examples: :r .\sample.sql and $(SampleVariable) are comments only.






*/

/*
SAMPLE NAME: InitializeSyntheticTaskQueue
SAMPLE AUTHOR: Fixture generator
SAMPLE DATE: 2000-01-01

SAMPLE PURPOSE: Mark existing synthetic delivery tasks as pending.


SAMPLE HISTORY:
2000-01-01 Sample contributor - initial fictional test scenario.


*/

/* Synthetic fixture note 009. */
UPDATE TaskDeliveryProcess SET IsPending = 1
 WHERE IsPending = Cast(0 as bit)
   AND ([StateCode] > 0 OR DeliveryProcessCode IN (SELECT OriginCode FROM [TaskInbox] with(nolock) WHERE TaskCategory = 5021))
GO


-- Synthetic fixture note 010.
/*
Synthetic fixture note 011: fictional deployment scenario.


*/

DECLARE @capabilityCode INT
DECLARE @capabilitiesToAssign TABLE
(
    CapabilityItem INT
);

/*
Synthetic fixture note 012: fictional deployment scenario.









*/
INSERT INTO @capabilitiesToAssign (CapabilityItem)
VALUES (6140), (6151), (5116), (6177), (6183), (6180), (6191), (6225)
DECLARE capability_cursor CURSOR FOR
SELECT CapabilityItem
FROM   @capabilitiesToAssign

OPEN capability_cursor

FETCH next FROM capability_cursor INTO @capabilityCode

-- Synthetic fixture note 013.
WHILE @@FETCH_STATUS = 0
BEGIN

	INSERT INTO dbo.CapabilityAssignment(CapabilityCode, TenantCode, ChangedAt)
	SELECT @capabilityCode, Tenant.TenantCode, GETUTCDATE() FROM dbo.Tenant WITH (NOLOCK)
	LEFT JOIN dbo.CapabilityAssignment assignment
	ON Tenant.TenantCode = assignment.TenantCode AND CapabilityCode = @capabilityCode
	WHERE assignment.AssignmentCode IS NULL

	FETCH next FROM capability_cursor INTO @capabilityCode
END

CLOSE capability_cursor

DEALLOCATE capability_cursor
/*
Synthetic fixture note 014: fictional deployment scenario.
*/
DECLARE @partnerCapabilityCode INT
DECLARE @partnerCapabilitiesToAssign TABLE
(
    CapabilityItem INT
);
/*
Synthetic fixture note 015: fictional deployment scenario.




*/
INSERT INTO @partnerCapabilitiesToAssign (CapabilityItem) VALUES (6224), (6218)
DECLARE partner_capability_cursor CURSOR FOR
SELECT CapabilityItem
FROM   @partnerCapabilitiesToAssign
OPEN partner_capability_cursor
FETCH next FROM partner_capability_cursor INTO @partnerCapabilityCode
-- Synthetic fixture note 016.
WHILE @@FETCH_STATUS = 0
BEGIN
	INSERT INTO dbo.CapabilityAssignment(CapabilityCode, TenantCode, ChangedAt)
	SELECT @partnerCapabilityCode, tenantRow.TenantCode, GETUTCDATE() FROM dbo.Tenant tenantRow WITH (NOLOCK)
	LEFT JOIN dbo.CapabilityAssignment assignment
	ON tenantRow.TenantCode = assignment.TenantCode AND CapabilityCode = @partnerCapabilityCode
	WHERE assignment.AssignmentCode IS NULL AND tenantRow.IsPartnerActive = 1
	FETCH next FROM partner_capability_cursor INTO @partnerCapabilityCode
END
CLOSE partner_capability_cursor
DEALLOCATE partner_capability_cursor

-- Synthetic fixture note 020.
-- Synthetic fixture note 021.
-- Synthetic fixture note 022.

-- Synthetic fixture note 023.
IF NOT EXISTS(SELECT * FROM  dbo.SampleRuntimeSettings WHERE SettingCode = 'SampleSetting010')
    INSERT INTO dbo.SampleRuntimeSettings (SettingCode, SettingValue, SettingNote)
    VALUES ('SampleSetting010', 'SyntheticValue001', 'SyntheticValue002')
ELSE
    UPDATE [dbo].[SampleRuntimeSettings] SET SettingValue = 'SyntheticValue001' WHERE SettingCode = 'SampleSetting010' AND SettingValue = 'SyntheticValue003'


-- Synthetic fixture note 081.
IF NOT EXISTS(SELECT * FROM dbo.SampleRuntimeSettings WHERE SettingCode = 'SampleSetting065')
BEGIN
    INSERT INTO dbo.SampleRuntimeSettings (SettingCode, SettingValue, SettingNote)
    VALUES ('SampleSetting065', 'SyntheticValue001', 'SyntheticValue058')
END

-- Synthetic fixture note 082.
IF NOT EXISTS(SELECT * FROM dbo.SampleRuntimeSettings WHERE SettingCode = 'SampleSetting066')
BEGIN
    INSERT INTO dbo.SampleRuntimeSettings (SettingCode, SettingValue, SettingNote)
    VALUES ('SampleSetting066', 'SyntheticValue001', 'SyntheticValue059')
END

-- Synthetic fixture note 083.
IF NOT EXISTS(SELECT * FROM dbo.SampleRuntimeSettings WHERE SettingCode = 'SampleSetting067')
BEGIN
    INSERT INTO dbo.SampleRuntimeSettings (SettingCode, SettingValue, SettingNote)
    VALUES ('SampleSetting067', 'SyntheticValue001', 'SyntheticValue060')
END

-- Synthetic fixture note 084.
IF NOT EXISTS(SELECT * FROM dbo.SampleRuntimeSettings WHERE SettingCode = 'SampleSetting068')
BEGIN
    INSERT INTO dbo.SampleRuntimeSettings (SettingCode, SettingValue, SettingNote)
    VALUES ('SampleSetting068', 'SyntheticValue003', 'SyntheticValue061')
END

-- Synthetic fixture note 085.
IF NOT EXISTS(SELECT * FROM dbo.SampleRuntimeSettings WHERE SettingCode = 'SampleSetting069')
BEGIN
    INSERT INTO dbo.SampleRuntimeSettings (SettingCode, SettingValue, SettingNote)
    VALUES ('SampleSetting069', 'SyntheticValue003', 'SyntheticValue062')
END

-- Synthetic fixture note 086.
IF NOT EXISTS(SELECT * FROM dbo.SampleRuntimeSettings WHERE SettingCode = 'SampleSetting070')
BEGIN
    INSERT INTO dbo.SampleRuntimeSettings (SettingCode, SettingValue, SettingNote)
    VALUES ('SampleSetting070', 'SyntheticValue003', 'SyntheticValue063')
END

-- Synthetic fixture note 087.
IF NOT EXISTS(SELECT * FROM dbo.SampleRuntimeSettings WHERE SettingCode = 'SampleSetting071')
BEGIN
    INSERT INTO dbo.SampleRuntimeSettings (SettingCode, SettingValue, SettingNote)
    VALUES ('SampleSetting071', 'SyntheticValue001', 'SyntheticValue064')
END

-- Synthetic fixture note 088.
-- Synthetic fixture note 089.
-- Synthetic fixture note 090.
MERGE INTO SampleRuntimeSettings AS Target
USING (VALUES
  ( N'SampleSetting072', N'SyntheticValue065', N'SyntheticValue066'),
  ( N'SampleSetting075', N'SyntheticValue067', N'SyntheticValue068'),
  ( N'SampleSetting076', N'SyntheticValue067', N'SyntheticValue068'),
  ( N'SampleSetting077', N'SyntheticValue067', N'SyntheticValue068'),
  ( N'SampleSetting078', N'SyntheticValue067', N'SyntheticValue068'),
  ( N'SampleSetting079', N'SyntheticValue069', N'SyntheticValue068')
  

)
AS Source (SettingCode, SettingValue, SettingNote) ON Target.SettingCode = Source.SettingCode  -- Synthetic fixture note 104.
WHEN NOT MATCHED BY TARGET THEN
	INSERT (SettingCode, SettingValue, SettingNote) VALUES (SettingCode, SettingValue, SettingNote); -- Synthetic fixture note 105.
GO
-- Synthetic fixture note 106.

DELETE FROM dbo.CapabilityAssignment WHERE CapabilityCode in (6156, 6154, 6162, 6178, 6190, 6117, 6189, 6180, 6157)
-- Synthetic fixture note 107.

IF EXISTS (SELECT * from SampleRuntimeSettings where SettingCode='SampleSetting073')
BEGIN
	DELETE FROM dbo.SampleRuntimeSettings where SettingCode='SampleSetting073'
END
delete from TaskBridge where TaskCategory=5039 and OriginCode=5005
-- Synthetic fixture note 130.
/*
Synthetic fixture note 131: fictional deployment scenario.
*/

IF NOT EXISTS(SELECT * FROM [dbo].[DisplayPalette] WHERE DisplayLabel='SampleSetting074')
BEGIN
  INSERT INTO [dbo].[DisplayPalette] ([DisplayLabel], [IsAvailable])
  VALUES ('SampleSetting074', 1)
END
/*
Post-Deployment Script Template
Synthetic application updates; no external includes are needed.
Examples: :r .\sample.sql and $(SampleVariable) are comments only.






*/
/* Synthetic fixture note 133. */
IF  EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[RetiredTaskPool]') AND type in (N'U'))
DROP TABLE [dbo].[RetiredTaskPool]


-- Synthetic fixture note 134.
SET NOCOUNT ON;
IF EXISTS (SELECT 1 FROM sys.objects WHERE name = 'SampleDeploymentAudit' AND type = 'U')
BEGIN
DELETE FROM dbo.SampleDeploymentAudit

WHERE ReleaseLabel NOT IN (

    SELECT TOP 1 ReleaseLabel

    FROM dbo.SampleDeploymentAudit

    ORDER BY AppliedAt DESC

)
END

GO

GO
PRINT N'Synthetic deployment message 16.';


GO
