FROM mcr.microsoft.com/mssql/server:2022-latest
ENV ACCEPT_EULA=Y
# Secrets are NOT baked into the image: MSSQL_SA_PASSWORD and TEST_USER_PASSWORD must be provided at run time
# (docker run -e ... / Kubernetes secret).
COPY ./initdb.sql /initdb.sql
COPY ./initdb.sh /initdb.sh
EXPOSE 1433
CMD ["/bin/bash", "/initdb.sh"]
