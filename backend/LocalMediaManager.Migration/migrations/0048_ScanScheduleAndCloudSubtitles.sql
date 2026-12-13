-- Incremental scan cadence and on-demand cloud subtitles. Kept separate from
-- 0047 because 0047 may already be applied by 3.5.7.x.
ALTER TABLE Libraries ADD COLUMN ScanSchedule TEXT NOT NULL DEFAULT 'manual' CHECK (ScanSchedule IN ('manual','daily','weekly'));

CREATE TABLE IF NOT EXISTS CloudSubtitleFiles(
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    MovieId INTEGER NOT NULL REFERENCES Movies(Id) ON DELETE CASCADE,
    MediaFileId INTEGER NOT NULL REFERENCES MediaFiles(Id) ON DELETE CASCADE,
    LibraryId INTEGER NOT NULL REFERENCES Libraries(Id) ON DELETE CASCADE,
    RelativePath TEXT NOT NULL,
    FileName TEXT NOT NULL,
    Format TEXT NOT NULL CHECK(Format IN ('srt','ass')),
    CreatedAt TEXT NOT NULL,
    UpdatedAt TEXT NOT NULL,
    UNIQUE(MediaFileId,RelativePath)
);
CREATE INDEX IF NOT EXISTS IX_CloudSubtitleFiles_MovieId ON CloudSubtitleFiles(MovieId);

INSERT INTO DatabaseMetadata(Key, Value) VALUES('SchemaVersion', '48')
ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
