-- ---------------------------------------------------------------------------------------------------------------------
-- Offline PACS nodes: what the STATE database keeps about them (gaps G47 and G57; owner decisions D-OFF-1, 2, 4, 8 and
-- 11 of 15 Dec 2026; design docs/offline/2026-12-15/01-architecture-and-design.md sections 5a, 7 and 8a).
--
--   sync_society_registry  one row per society per offline episode: where its record lives, since when, the node's key,
--                          and the date up to which the state has already reported its figures (D-OFF-8).
--   sync_id_block          the surrogate ids reserved for a node, per table (D-OFF-1). The state moved its own
--                          AUTO_INCREMENT past IdHi when it issued the row, so a node's new rows can never take an id
--                          the state will use, and taking them in never moves the state's counter.
--   sync_pack_ledger       one row per pack received or produced: sequence, hash chain, outcome, check results.
--   sync_ingest_deleted    every row a ledger pack removed at the state (D-OFF-4), kept for the audit team.
--
-- None of the four ever travels in a pack: build/generate-table-classification.py excludes ^sync_.
-- Empty in a state with no offline society, and nothing reads them there.
--
-- DBA: four new tables, no data moves. Safe to run repeatedly. Written by `ops/l2r2 offline` only, never by hand.
-- ---------------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS `sync_society_registry` (
  `RegistryId` bigint NOT NULL AUTO_INCREMENT,
  `PacsId` bigint NOT NULL,
  `Episode` int NOT NULL COMMENT '1 for the first time offline, +1 each time the society goes offline again',
  `SyncState` varchar(20) NOT NULL COMMENT 'CARVING, OFFLINE-RECORD, RETURNING or ONLINE',
  `NodeId` varchar(100) DEFAULT NULL,
  `SiteKeyThumbprint` varchar(128) DEFAULT NULL COMMENT 'The key that must sign this node''s ledger packs',
  `PlannedYears` int NOT NULL DEFAULT 1 COMMENT 'Sized the id blocks',
  `FrozenOn` date NOT NULL COMMENT 'The society''s last day-end at the state',
  `OfflineOn` date DEFAULT NULL,
  `ReturnedOn` date DEFAULT NULL,
  `ReportedUpTo` date DEFAULT NULL COMMENT 'D-OFF-8: figures up to this date are already reported; a pack changing them is flagged',
  `LastLedgerSeq` bigint NOT NULL DEFAULT 0,
  `WatermarkDate` date DEFAULT NULL COMMENT 'The last business day the state holds for this society',
  `AddedBy` varchar(100) DEFAULT NULL,
  `created_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
  `UpdatedBy` varchar(100) DEFAULT NULL,
  `updated_at` datetime DEFAULT NULL,
  PRIMARY KEY (`RegistryId`),
  UNIQUE KEY `ux_sync_society_registry_episode` (`PacsId`,`Episode`),
  KEY `ix_sync_society_registry_state` (`SyncState`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `sync_id_block` (
  `BlockId` bigint NOT NULL AUTO_INCREMENT,
  `PacsId` bigint NOT NULL,
  `Episode` int NOT NULL,
  `TableName` varchar(64) NOT NULL,
  `KeyColumn` varchar(64) NOT NULL,
  `IdLo` bigint NOT NULL,
  `IdHi` bigint NOT NULL,
  `IssuedIn` varchar(60) NOT NULL DEFAULT 'carve-out' COMMENT 'carve-out, or the policy pack that carried a renewal',
  `AddedBy` varchar(100) DEFAULT NULL,
  `created_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
  PRIMARY KEY (`BlockId`),
  UNIQUE KEY `ux_sync_id_block_range` (`TableName`,`IdLo`),
  KEY `ix_sync_id_block_society` (`PacsId`,`Episode`,`TableName`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `sync_pack_ledger` (
  `PackLedgerId` bigint NOT NULL AUTO_INCREMENT,
  `PacsId` bigint NOT NULL,
  `Episode` int NOT NULL,
  `PackType` varchar(20) NOT NULL COMMENT 'Ledger, Policy or SiteData',
  `PackSeq` bigint NOT NULL,
  `PackId` varchar(120) NOT NULL,
  `ManifestSha256` char(64) NOT NULL,
  `PrevPackHash` char(64) NOT NULL,
  `SchemaFingerprint` char(64) NOT NULL,
  `Outcome` varchar(20) NOT NULL COMMENT 'APPLIED, PRODUCED or REFUSED',
  `RowsCarried` bigint NOT NULL DEFAULT 0,
  `RowsDeleted` bigint NOT NULL DEFAULT 0,
  `CheckResults` longtext COMMENT 'R-01 to R-12 as JSON',
  `ProducedAt` datetime NOT NULL,
  `AddedBy` varchar(100) DEFAULT NULL,
  `created_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
  PRIMARY KEY (`PackLedgerId`),
  UNIQUE KEY `ux_sync_pack_ledger_pack` (`PacsId`,`Episode`,`PackType`,`PackSeq`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `sync_ingest_deleted` (
  `DeletedId` bigint NOT NULL AUTO_INCREMENT,
  `PackLedgerId` bigint NOT NULL,
  `PacsId` bigint NOT NULL,
  `TableName` varchar(64) NOT NULL,
  `RowData` longtext NOT NULL COMMENT 'The removed row as JSON, column name to value',
  `created_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
  PRIMARY KEY (`DeletedId`),
  KEY `ix_sync_ingest_deleted_pack` (`PackLedgerId`,`TableName`),
  KEY `ix_sync_ingest_deleted_society` (`PacsId`,`TableName`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
