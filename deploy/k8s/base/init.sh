#!/bin/sh
set -eu
# Values are fixed application database names, not user-supplied SQL identifiers.
for database in analytics group_dashboard; do
  if ! psql -d postgres -tAc "SELECT 1 FROM pg_database WHERE datname='$database'" | grep -qx 1; then
    createdb --owner="$PGUSER" "$database"
  fi
done
