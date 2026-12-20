CREATE TABLE "FilesetFailedPath" (
    "FilesetID" INTEGER NOT NULL,
    "Path" TEXT NOT NULL,
    "Reason" TEXT NOT NULL,
    "InFileset" INTEGER NOT NULL
);
CREATE INDEX "FilesetFailedPathFilesetID" ON "FilesetFailedPath" ("FilesetID");
