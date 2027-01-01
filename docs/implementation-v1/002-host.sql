PRAGMA foreign_keys=ON;
CREATE TABLE control(
 project TEXT NOT NULL,scope TEXT NOT NULL,epoch INTEGER NOT NULL CHECK(epoch>=0),
 level INTEGER NOT NULL CHECK(level BETWEEN 0 AND 5),config_rev INTEGER NOT NULL,
 PRIMARY KEY(project,scope));
CREATE TABLE consumed_permits(
 project TEXT NOT NULL,permit TEXT NOT NULL,scope TEXT NOT NULL,epoch INTEGER NOT NULL,
 PRIMARY KEY(project,permit), FOREIGN KEY(project,scope) REFERENCES control(project,scope));
CREATE TABLE ledger(
 project TEXT NOT NULL,instance TEXT NOT NULL,session TEXT NOT NULL,
 scope TEXT NOT NULL,epoch INTEGER NOT NULL,request TEXT NOT NULL,
 action_id TEXT NOT NULL, intent_json TEXT NOT NULL,
 status TEXT NOT NULL CHECK(status IN ('Submitting','Submitted','Unknown','Confirmed','Failed','Cancelled')),
 revision INTEGER NOT NULL DEFAULT 0,
 PRIMARY KEY(project,instance,session,request), UNIQUE(project,action_id),
 FOREIGN KEY(project,scope) REFERENCES control(project,scope));
CREATE INDEX pending_action ON ledger(project,scope,status);
CREATE TABLE evidence(
 project TEXT NOT NULL,receipt TEXT NOT NULL,action_id TEXT NOT NULL,
 body TEXT NOT NULL,PRIMARY KEY(project,receipt),
 FOREIGN KEY(project,action_id) REFERENCES ledger(project,action_id));
PRAGMA user_version=1;
