-- Allow .vtt and .ssa cloud subtitles alongside .srt and .ass so cloud scans
-- do not roll back with SQLITE_CONSTRAINT when encountering VTT/SSA sidecars.
CREATE TABLE CloudSubtitleFiles_new(
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    MovieId INTEGER NOT NULL REFERENCES Movies(Id) ON DELETE CASCADE,
    MediaFileId INTEGER NOT NULL REFERENCES MediaFiles(Id) ON DELETE CASCADE,
    LibraryId INTEGER NOT NULL REFERENCES Libraries(Id) ON DELETE CASCADE,
    RelativePath TEXT NOT NULL,
    FileName TEXT NOT NULL,
    Format TEXT NOT NULL CHECK(Format IN ('srt','ass','ssa','vtt')),
    CreatedAt TEXT NOT NULL,
    UpdatedAt TEXT NOT NULL,
    UNIQUE(MediaFileId,RelativePath)
);

INSERT INTO CloudSubtitleFiles_new(Id,MovieId,MediaFileId,LibraryId,RelativePath,FileName,Format,CreatedAt,UpdatedAt)
SELECT Id,MovieId,MediaFileId,LibraryId,RelativePath,FileName,Format,CreatedAt,UpdatedAt
  FROM CloudSubtitleFiles;

DROP TABLE CloudSubtitleFiles;
ALTER TABLE CloudSubtitleFiles_new RENAME TO CloudSubtitleFiles;
CREATE INDEX IF NOT EXISTS IX_CloudSubtitleFiles_MovieId ON CloudSubtitleFiles(MovieId);

INSERT INTO DatabaseMetadata(Key, Value) VALUES('SchemaVersion', '49')
ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
