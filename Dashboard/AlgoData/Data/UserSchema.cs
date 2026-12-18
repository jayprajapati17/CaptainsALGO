using Microsoft.EntityFrameworkCore;

namespace AlgoData.Data;

/// <summary>
/// Creates the login and broker tables (`AppUsers`, `AuditLog`, `BrokerAccounts`) when they do not exist. Safe to run on every start.
/// The Dashboard calls this at startup, so no separate SQL script has to be run by hand.
/// </summary>
public static class UserSchema
{
    private const string Sql = @"
IF OBJECT_ID('dbo.AppUsers') IS NULL
BEGIN
    CREATE TABLE dbo.AppUsers (
        Id                 INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Email              NVARCHAR(200)  NOT NULL,
        DisplayName        NVARCHAR(100)  NOT NULL,
        PasswordHash       NVARCHAR(400)  NOT NULL,
        Role               NVARCHAR(20)   NOT NULL,
        IsActive           BIT            NOT NULL CONSTRAINT DF_AppUsers_IsActive DEFAULT 1,
        MustChangePassword BIT            NOT NULL CONSTRAINT DF_AppUsers_MustChange DEFAULT 0,
        FailedLogins       INT            NOT NULL CONSTRAINT DF_AppUsers_Failed DEFAULT 0,
        LockedUntil        DATETIMEOFFSET NULL,
        LiveApproved       BIT            NOT NULL CONSTRAINT DF_AppUsers_Live DEFAULT 0,
        CreatedAt          DATETIMEOFFSET NOT NULL,
        LastLoginAt        DATETIMEOFFSET NULL,
        CreatedByUserId    INT            NULL
    );
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_AppUsers_Email' AND object_id = OBJECT_ID('dbo.AppUsers'))
    CREATE UNIQUE INDEX UX_AppUsers_Email ON dbo.AppUsers (Email);

IF OBJECT_ID('dbo.AuditLog') IS NULL
BEGIN
    CREATE TABLE dbo.AuditLog (
        Id        BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        At        DATETIMEOFFSET NOT NULL,
        UserId    INT            NULL,
        UserEmail NVARCHAR(200)  NOT NULL,
        Action    NVARCHAR(60)   NOT NULL,
        Detail    NVARCHAR(500)  NOT NULL,
        Ip        NVARCHAR(60)   NOT NULL
    );
    CREATE INDEX IX_AuditLog_At ON dbo.AuditLog (At DESC);
END;

IF OBJECT_ID('dbo.BrokerAccounts') IS NULL
BEGIN
    CREATE TABLE dbo.BrokerAccounts (
        Id             INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        UserId         INT            NOT NULL,
        BrokerType     NVARCHAR(20)   NOT NULL,
        Label          NVARCHAR(100)  NOT NULL,
        ClientCode     NVARCHAR(50)   NOT NULL CONSTRAINT DF_Broker_Client DEFAULT '',
        ApiKeyEnc      NVARCHAR(1000) NOT NULL CONSTRAINT DF_Broker_Key DEFAULT '',
        ApiSecretEnc   NVARCHAR(1000) NOT NULL CONSTRAINT DF_Broker_Secret DEFAULT '',
        RedirectUri    NVARCHAR(300)  NOT NULL CONSTRAINT DF_Broker_Redirect DEFAULT '',
        TokenEnc       NVARCHAR(4000) NOT NULL CONSTRAINT DF_Broker_Token DEFAULT '',
        TokenIssuedAt  DATETIMEOFFSET NULL,
        TokenExpiresAt DATETIMEOFFSET NULL,
        LastCheckAt    DATETIMEOFFSET NULL,
        LastMessage    NVARCHAR(300)  NOT NULL CONSTRAINT DF_Broker_Msg DEFAULT '',
        CreatedAt      DATETIMEOFFSET NOT NULL
    );
    CREATE INDEX IX_BrokerAccounts_User ON dbo.BrokerAccounts (UserId);
END;

IF OBJECT_ID('dbo.UserStrategyPrefs') IS NULL
    CREATE TABLE dbo.UserStrategyPrefs (
        UserId   INT          NOT NULL,
        Strategy NVARCHAR(30) NOT NULL,
        Enabled  BIT          NOT NULL CONSTRAINT DF_USP_Enabled DEFAULT 1,
        Lots     INT          NOT NULL CONSTRAINT DF_USP_Lots DEFAULT 1,
        CONSTRAINT PK_UserStrategyPrefs PRIMARY KEY (UserId, Strategy)
    );

IF OBJECT_ID('dbo.UserTradeSettings') IS NULL
    CREATE TABLE dbo.UserTradeSettings (
        UserId         INT           NOT NULL PRIMARY KEY,
        DailyLossLimit DECIMAL(18,2) NULL
    );
IF OBJECT_ID('dbo.UserTradeSettings') IS NOT NULL AND COL_LENGTH('dbo.UserTradeSettings', 'TelegramChatId') IS NULL
    ALTER TABLE dbo.UserTradeSettings ADD TelegramChatId NVARCHAR(64) NULL;

-- Per-user copies of trades: UserId (null = the Owner's own master row) and SourcePositionId (the master a copy mirrors).
IF OBJECT_ID('dbo.Positions') IS NOT NULL AND COL_LENGTH('dbo.Positions', 'UserId') IS NULL
    ALTER TABLE dbo.Positions ADD UserId INT NULL;
IF OBJECT_ID('dbo.Positions') IS NOT NULL AND COL_LENGTH('dbo.Positions', 'SourcePositionId') IS NULL
    ALTER TABLE dbo.Positions ADD SourcePositionId INT NULL;
IF OBJECT_ID('dbo.Positions') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Positions_UserId' AND object_id = OBJECT_ID('dbo.Positions'))
    EXEC('CREATE INDEX IX_Positions_UserId ON dbo.Positions (UserId, Status)');
IF OBJECT_ID('dbo.Positions') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Positions_Source' AND object_id = OBJECT_ID('dbo.Positions'))
    EXEC('CREATE INDEX IX_Positions_Source ON dbo.Positions (SourcePositionId)');
";

    public static Task EnsureAsync(NiftyBotDbContext db, CancellationToken ct = default) =>
        db.Database.ExecuteSqlRawAsync(Sql, ct);
}