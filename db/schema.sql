-- جداول الزيارات الميدانية (آمنة للتشغيل أكتر من مرة)
IF OBJECT_ID(N'dbo.Clients') IS NULL
CREATE TABLE dbo.Clients(
  Id nvarchar(100) NOT NULL PRIMARY KEY,
  Name nvarchar(200) NULL, Phone nvarchar(50) NULL, Sector nvarchar(100) NULL, Size nvarchar(50) NULL,
  Data nvarchar(max) NOT NULL CHECK (ISJSON(Data)=1),
  Updated datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME());

IF OBJECT_ID(N'dbo.Plans') IS NULL
CREATE TABLE dbo.Plans(
  Id nvarchar(100) NOT NULL PRIMARY KEY,
  Rep nvarchar(100) NULL, PlanDate date NULL,
  Data nvarchar(max) NOT NULL CHECK (ISJSON(Data)=1),
  Updated datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME());

IF OBJECT_ID(N'dbo.Visits') IS NULL
CREATE TABLE dbo.Visits(
  Id nvarchar(100) NOT NULL PRIMARY KEY,
  Rep nvarchar(100) NULL, VisitDate date NULL, ClientId nvarchar(100) NULL, Status nvarchar(30) NULL,
  Data nvarchar(max) NOT NULL CHECK (ISJSON(Data)=1),
  Updated datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME());

IF OBJECT_ID(N'dbo.Settings') IS NULL
CREATE TABLE dbo.Settings(
  Id nvarchar(100) NOT NULL PRIMARY KEY,
  Data nvarchar(max) NOT NULL CHECK (ISJSON(Data)=1),
  Updated datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME());

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Plans_Date_Rep')
  CREATE INDEX IX_Plans_Date_Rep ON dbo.Plans(PlanDate, Rep);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Visits_Date_Rep')
  CREATE INDEX IX_Visits_Date_Rep ON dbo.Visits(VisitDate, Rep);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Visits_Client')
  CREATE INDEX IX_Visits_Client ON dbo.Visits(ClientId);

IF OBJECT_ID(N'dbo.Users') IS NULL
CREATE TABLE dbo.Users(
  Id nvarchar(100) NOT NULL PRIMARY KEY,
  Username nvarchar(100) NOT NULL, Hash nvarchar(200) NOT NULL,
  Role nvarchar(10) NOT NULL, RepId nvarchar(100) NULL, Active bit NOT NULL DEFAULT 1);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='UX_Users_Username')
  CREATE UNIQUE INDEX UX_Users_Username ON dbo.Users(Username);

IF COL_LENGTH('dbo.Users','Changed') IS NULL ALTER TABLE dbo.Users ADD Changed bit NOT NULL DEFAULT 0;

IF OBJECT_ID(N'dbo.Tracks') IS NULL
CREATE TABLE dbo.Tracks(
  Id bigint IDENTITY(1,1) PRIMARY KEY, Rep nvarchar(100) NOT NULL,
  T datetime2(0) NOT NULL DEFAULT SYSUTCDATETIME(), Lat float NOT NULL, Lng float NOT NULL, Acc float NULL);
IF COL_LENGTH('dbo.Tracks','Speed') IS NULL ALTER TABLE dbo.Tracks ADD Speed float NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Tracks_T_Rep')
  CREATE INDEX IX_Tracks_T_Rep ON dbo.Tracks(T, Rep);

IF COL_LENGTH('dbo.Users','Email') IS NULL ALTER TABLE dbo.Users ADD Email nvarchar(200) NULL;
IF COL_LENGTH('dbo.Users','Ver') IS NULL ALTER TABLE dbo.Users ADD Ver int NOT NULL DEFAULT 0;
IF OBJECT_ID(N'dbo.PwReset') IS NULL
CREATE TABLE dbo.PwReset(TokenHash char(64) NOT NULL PRIMARY KEY, UserId nvarchar(100) NOT NULL, Expires datetime2 NOT NULL, Used bit NOT NULL DEFAULT 0);

IF OBJECT_ID(N'dbo.AiConfig') IS NULL
CREATE TABLE dbo.AiConfig(Id int NOT NULL PRIMARY KEY, Provider nvarchar(20) NOT NULL, Model nvarchar(100) NULL, KeyEnc nvarchar(max) NULL);

IF COL_LENGTH('dbo.Users','Tpl') IS NULL ALTER TABLE dbo.Users ADD Tpl nvarchar(max) NULL;

IF OBJECT_ID(N'dbo.Files') IS NULL
CREATE TABLE dbo.Files(Id nvarchar(40) NOT NULL PRIMARY KEY, ClientId nvarchar(100) NOT NULL, Name nvarchar(260) NOT NULL,
  Kind nvarchar(50) NULL, Ctype nvarchar(120) NULL, Size int NOT NULL, Data varbinary(max) NOT NULL,
  At datetime2(0) NOT NULL DEFAULT SYSUTCDATETIME(), ByUser nvarchar(100) NULL);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Files_Client')
  CREATE INDEX IX_Files_Client ON dbo.Files(ClientId);

GO
-- ===== تعدد الشركات: كل الجداول عليها عمود Co (كود الشركة). البيانات الحالية = jawda (متاجر الجودة لتقنية المعلومات) =====
IF OBJECT_ID(N'dbo.Companies') IS NULL
CREATE TABLE dbo.Companies(Code nvarchar(40) NOT NULL PRIMARY KEY, Name nvarchar(200) NOT NULL, Active bit NOT NULL DEFAULT 1,
  Created datetime2(0) NOT NULL DEFAULT SYSUTCDATETIME(), Notes nvarchar(1000) NULL);
IF NOT EXISTS (SELECT 1 FROM dbo.Companies WHERE Code='jawda')
  INSERT dbo.Companies(Code,Name) VALUES('jawda',N'متاجر الجودة لتقنية المعلومات');
GO
IF COL_LENGTH('dbo.Clients','Co') IS NULL ALTER TABLE dbo.Clients ADD Co nvarchar(40) NOT NULL CONSTRAINT DF_Clients_Co DEFAULT 'jawda';
IF COL_LENGTH('dbo.Plans','Co') IS NULL ALTER TABLE dbo.Plans ADD Co nvarchar(40) NOT NULL CONSTRAINT DF_Plans_Co DEFAULT 'jawda';
IF COL_LENGTH('dbo.Visits','Co') IS NULL ALTER TABLE dbo.Visits ADD Co nvarchar(40) NOT NULL CONSTRAINT DF_Visits_Co DEFAULT 'jawda';
IF COL_LENGTH('dbo.Settings','Co') IS NULL ALTER TABLE dbo.Settings ADD Co nvarchar(40) NOT NULL CONSTRAINT DF_Settings_Co DEFAULT 'jawda';
IF COL_LENGTH('dbo.Users','Co') IS NULL ALTER TABLE dbo.Users ADD Co nvarchar(40) NOT NULL CONSTRAINT DF_Users_Co DEFAULT 'jawda';
IF COL_LENGTH('dbo.Tracks','Co') IS NULL ALTER TABLE dbo.Tracks ADD Co nvarchar(40) NOT NULL CONSTRAINT DF_Tracks_Co DEFAULT 'jawda';
IF COL_LENGTH('dbo.Files','Co') IS NULL ALTER TABLE dbo.Files ADD Co nvarchar(40) NOT NULL CONSTRAINT DF_Files_Co DEFAULT 'jawda';
GO
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name='UX_Users_Username') DROP INDEX UX_Users_Username ON dbo.Users;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='UX_Users_Co_Username') CREATE UNIQUE INDEX UX_Users_Co_Username ON dbo.Users(Co,Username);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Clients_T') CREATE INDEX IX_Clients_T ON dbo.Clients(Co);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Visits_T') CREATE INDEX IX_Visits_T ON dbo.Visits(Co, VisitDate);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Plans_T') CREATE INDEX IX_Plans_T ON dbo.Plans(Co, PlanDate);
GO
-- ===== البريد: إيميل كل يوزر (كلمة السر مشفرة) =====
IF OBJECT_ID(N'dbo.MailAccounts') IS NULL
CREATE TABLE dbo.MailAccounts(UserId nvarchar(100) NOT NULL PRIMARY KEY, Co nvarchar(40) NOT NULL, Email nvarchar(200) NOT NULL, Name nvarchar(200) NULL,
  ImapHost nvarchar(200) NOT NULL, ImapPort int NOT NULL, SmtpHost nvarchar(200) NOT NULL, SmtpPort int NOT NULL, Login nvarchar(200) NOT NULL,
  Pass nvarchar(max) NOT NULL, Sig nvarchar(2000) NULL, SigImg varbinary(max) NULL, SigType nvarchar(40) NULL, Updated datetime2(0) NOT NULL DEFAULT SYSUTCDATETIME());

-- أكتر من إيميل لكل يوزر (البرنامج بينقل الحسابات القديمة من MailAccounts لوحده)
IF OBJECT_ID(N'dbo.MailBoxes') IS NULL
CREATE TABLE dbo.MailBoxes(Id int IDENTITY(1,1) NOT NULL PRIMARY KEY, UserId nvarchar(100) NOT NULL, Co nvarchar(40) NOT NULL, Email nvarchar(200) NOT NULL, Name nvarchar(200) NULL,
  ImapHost nvarchar(200) NOT NULL, ImapPort int NOT NULL, SmtpHost nvarchar(200) NOT NULL, SmtpPort int NOT NULL, Login nvarchar(200) NOT NULL,
  Pass nvarchar(max) NOT NULL, Sig nvarchar(2000) NULL, SigImg varbinary(max) NULL, SigType nvarchar(40) NULL, Updated datetime2(0) NOT NULL DEFAULT SYSUTCDATETIME(), INDEX IX_MailBoxes_U (UserId, Co));
