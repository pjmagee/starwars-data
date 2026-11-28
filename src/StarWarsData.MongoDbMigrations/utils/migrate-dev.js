// ============================================================================
// Dev-only guarded wrapper around migrate.js for running migrations by hand.
// ============================================================================
//
// Requires an explicit TARGET_DB and refuses any production database, so a
// hand-run test can never hit prod even if the connection string points at the
// shared server. Prod receives migrations only via the deploy pipeline
// (Dockerfile -> migrate.js with STARWARS_DB), which does not use this file.
//
// Usage:
//   mongosh "$CONN" --quiet \
//     --eval 'TARGET_DB="starwars-dev"; MIGRATION="0019"' \
//     --file src/StarWarsData.MongoDbMigrations/utils/migrate-dev.js
//
// Accepts the same ACTION / MIGRATION / DRY_RUN options as migrate.js.

const path = require("path");

const target = typeof globalThis.TARGET_DB !== "undefined" ? globalThis.TARGET_DB : process.env.TARGET_DB;

if (!target) {
  throw new Error('migrate-dev.js: set TARGET_DB explicitly (e.g. --eval \'TARGET_DB="starwars-dev"\').');
}
if (/prod/i.test(target)) {
  throw new Error(`migrate-dev.js: refusing TARGET_DB="${target}". Production is migrated only by the deploy pipeline (Constitution Principle II).`);
}
if (typeof globalThis.STARWARS_DB !== "undefined" && globalThis.STARWARS_DB !== target) {
  throw new Error(`migrate-dev.js: STARWARS_DB="${globalThis.STARWARS_DB}" conflicts with TARGET_DB="${target}".`);
}

globalThis.STARWARS_DB = target;

const scriptDir = (() => {
  const idx = process.argv.indexOf("--file");
  if (idx >= 0 && process.argv[idx + 1]) return path.dirname(path.resolve(process.argv[idx + 1]));
  return path.resolve("src/StarWarsData.MongoDbMigrations/utils");
})();

load(path.resolve(scriptDir, "..", "migrate.js"));
