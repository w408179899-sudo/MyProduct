PRAGMA foreign_keys=ON;
CREATE TABLE events(
 project TEXT NOT NULL, eid TEXT NOT NULL, instance TEXT NOT NULL,
 session TEXT NOT NULL, stream TEXT NOT NULL, seq INTEGER NOT NULL CHECK(seq>=0),
 episode TEXT, kind TEXT NOT NULL, payload TEXT NOT NULL, digest TEXT NOT NULL,
 PRIMARY KEY(project,eid), UNIQUE(project,instance,session,stream,seq));
CREATE INDEX idx_episode ON events(project,instance,session,episode,stream,seq);
CREATE TABLE cursors(
 project TEXT NOT NULL, file_generation TEXT NOT NULL, offset_bytes INTEGER NOT NULL CHECK(offset_bytes>=0),
 PRIMARY KEY(project,file_generation));
CREATE TABLE quarantine(
 id INTEGER PRIMARY KEY, project TEXT NOT NULL, source_ref TEXT NOT NULL,
 reason TEXT NOT NULL, observed_digest TEXT NOT NULL);
CREATE TABLE revisions(
 project TEXT NOT NULL, scope TEXT NOT NULL, revision INTEGER NOT NULL,
 manifest TEXT NOT NULL, PRIMARY KEY(project,scope,revision));
CREATE TABLE jobs(
 id TEXT PRIMARY KEY NOT NULL, project TEXT NOT NULL, dedup TEXT NOT NULL,
 status TEXT NOT NULL CHECK(status IN
 ('Discovered','Analyzing','WaitingForData','WaitingForCapability','Ready',
  'Running','Retry','Paused','Evaluating','Verified','Rejected','Archived')),
 attempt INTEGER NOT NULL DEFAULT 0 CHECK(attempt>=0),
 owner TEXT, generation INTEGER NOT NULL DEFAULT 0,
 lease_until INTEGER, checkpoint TEXT, config TEXT NOT NULL,
 CHECK(status NOT IN ('Running','Evaluating') OR
       (owner IS NOT NULL AND lease_until IS NOT NULL)));
CREATE UNIQUE INDEX one_live_job ON jobs(project,dedup)
 WHERE status NOT IN ('Verified','Rejected','Archived');
CREATE TABLE releases(
 project TEXT NOT NULL, scope TEXT NOT NULL, revision INTEGER NOT NULL,
 current_bundle TEXT NOT NULL, previous_bundle TEXT,
 PRIMARY KEY(project,scope));

CREATE TABLE manifests(
 project TEXT NOT NULL, manifest TEXT NOT NULL, content TEXT NOT NULL, digest TEXT NOT NULL,
 PRIMARY KEY(project,manifest));
CREATE TABLE datasets(
 project TEXT NOT NULL, dataset TEXT NOT NULL, manifest TEXT NOT NULL, frozen_utc TEXT NOT NULL,
 PRIMARY KEY(project,dataset), FOREIGN KEY(project,manifest) REFERENCES manifests(project,manifest));
CREATE TABLE splits(
 project TEXT NOT NULL,dataset TEXT NOT NULL,root_id TEXT NOT NULL,
 part TEXT NOT NULL CHECK(part IN ('train','validation','test')),
 PRIMARY KEY(project,dataset,root_id),
 FOREIGN KEY(project,dataset) REFERENCES datasets(project,dataset));
CREATE TABLE samples(
 project TEXT NOT NULL,dataset TEXT NOT NULL,sample TEXT NOT NULL,root_id TEXT NOT NULL,
 task TEXT NOT NULL, quality TEXT NOT NULL, label_json TEXT NOT NULL,
 PRIMARY KEY(project,dataset,sample),
 FOREIGN KEY(project,dataset,root_id) REFERENCES splits(project,dataset,root_id));
CREATE TABLE lineage(
 project TEXT NOT NULL,dataset TEXT NOT NULL,sample TEXT NOT NULL,eid TEXT NOT NULL,
 PRIMARY KEY(project,dataset,sample,eid),
 FOREIGN KEY(project,dataset,sample) REFERENCES samples(project,dataset,sample),
 FOREIGN KEY(project,eid) REFERENCES events(project,eid));
CREATE INDEX lineage_event ON lineage(project,eid);
CREATE INDEX sample_task ON samples(project,dataset,task,quality);
CREATE TABLE evaluations(
 project TEXT NOT NULL, report TEXT NOT NULL,dataset TEXT NOT NULL,
 scope TEXT NOT NULL,candidate TEXT NOT NULL,baseline_rev INTEGER NOT NULL,
 verdict TEXT NOT NULL CHECK(verdict IN ('insufficient','fail','pass','stale')),
 evidence TEXT NOT NULL, PRIMARY KEY(project,report),
 FOREIGN KEY(project,dataset) REFERENCES datasets(project,dataset));
CREATE TABLE knowledge(
 project TEXT NOT NULL,kid TEXT NOT NULL,revision INTEGER NOT NULL,
 status TEXT NOT NULL,content TEXT NOT NULL,PRIMARY KEY(project,kid,revision));
CREATE TABLE dependencies(
 project TEXT NOT NULL,source_id TEXT NOT NULL,consumer_id TEXT NOT NULL,source_digest TEXT NOT NULL,
 PRIMARY KEY(project,source_id,consumer_id));
CREATE TABLE profiles(
 project TEXT NOT NULL,instance TEXT NOT NULL,profile TEXT NOT NULL,
 generator TEXT NOT NULL,seed TEXT NOT NULL,parameters TEXT NOT NULL,
 PRIMARY KEY(project,instance),UNIQUE(project,profile));
PRAGMA user_version=3;
