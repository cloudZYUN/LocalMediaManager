-- Remote storage connections are decoupled from libraries so one connection can
-- serve multiple local/cloud-mounted libraries.
CREATE TABLE IF NOT EXISTS RemoteConnections (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    Name TEXT NOT NULL COLLATE NOCASE UNIQUE,
    Protocol TEXT NOT NULL CHECK (Protocol IN ('openlist','webdav')),
    BaseUrl TEXT NOT NULL,
    Username TEXT NOT NULL DEFAULT '',
    SecretCipher TEXT NOT NULL DEFAULT '',
    RootPath TEXT NOT NULL DEFAULT '',
    Enabled INTEGER NOT NULL DEFAULT 1 CHECK (Enabled IN (0,1)),
    LastTestStatus TEXT NOT NULL DEFAULT 'Never',
    LastTestError TEXT NOT NULL DEFAULT '',
    LastTestAt TEXT,
    CreatedAt TEXT NOT NULL,
    UpdatedAt TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS IX_RemoteConnections_Enabled ON RemoteConnections(Enabled);

ALTER TABLE Libraries ADD COLUMN StorageType TEXT NOT NULL DEFAULT 'local';
ALTER TABLE Libraries ADD COLUMN RiskControlEnabled INTEGER NOT NULL DEFAULT 1 CHECK (RiskControlEnabled IN (0,1));
ALTER TABLE Libraries ADD COLUMN ReadRemoteNfo INTEGER NOT NULL DEFAULT 0 CHECK (ReadRemoteNfo IN (0,1));
ALTER TABLE Libraries ADD COLUMN NetworkPolicy TEXT NOT NULL DEFAULT 'direct';
ALTER TABLE Libraries ADD COLUMN RemoteConnectionId INTEGER;
ALTER TABLE Libraries ADD COLUMN RemoteRootPath TEXT NOT NULL DEFAULT '';

CREATE INDEX IF NOT EXISTS IX_Libraries_RemoteConnectionId ON Libraries(RemoteConnectionId);

INSERT INTO DatabaseMetadata(Key, Value) VALUES('SchemaVersion', '47')
ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
