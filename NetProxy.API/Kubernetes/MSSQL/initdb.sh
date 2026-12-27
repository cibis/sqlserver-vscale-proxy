#!/bin/bash
# Starts SQL Server and, once it accepts connections, creates the test login.
# Required environment: MSSQL_SA_PASSWORD, TEST_USER_PASSWORD
set -u

: "${MSSQL_SA_PASSWORD:?MSSQL_SA_PASSWORD must be set}"
: "${TEST_USER_PASSWORD:?TEST_USER_PASSWORD must be set}"

/opt/mssql/bin/sqlservr &
SQL_PID=$!

for i in $(seq 1 90); do
  if /opt/mssql-tools18/bin/sqlcmd -S localhost -U SA -P "$MSSQL_SA_PASSWORD" -C -Q "select 1" >/dev/null 2>&1; then
    echo "SQL Server is up, running initdb.sql"
    /opt/mssql-tools18/bin/sqlcmd -S localhost -U SA -P "$MSSQL_SA_PASSWORD" -C -b \
      -v TEST_USER_PASSWORD="$TEST_USER_PASSWORD" -i /initdb.sql && echo "init done" || echo "init FAILED"
    break
  fi
  sleep 2
done

wait $SQL_PID
