# Running the proxy and a test SQL Server on minikube

Everything lives in its own namespace (`vscale-proxy`) so it can be removed in one go.
Passwords are never stored in the repository: you create them as a Kubernetes secret from your shell.

All commands are run from this folder (`NetProxy.API/Kubernetes`). Examples use bash; on PowerShell use `$env:NAME = '...'`.

## 1. Build the images

```bash
# proxy (repository root)
docker build -t mssql-proxy:latest ../..

# SQL Server with a test login created at start-up
docker build -t mssql:latest ./MSSQL
```

## 2. Make the images available to minikube

```bash
minikube image load mssql-proxy:latest
minikube image load mssql:latest
```

`minikube image load` currently fails on Windows (`"wmic": executable file not found`). With the Docker driver the
minikube node is simply a container, so this works everywhere:

```bash
docker save mssql-proxy:latest | docker exec -i minikube docker load
docker save mssql:latest       | docker exec -i minikube docker load
```

## 3. Deploy

```bash
export SA_PASSWORD='<strong password>'          # SQL Server "sa"
export TEST_USER_PASSWORD='<another password>'  # login used by the tests

kubectl create namespace vscale-proxy
kubectl apply -f sqlstorage-volume.yaml
kubectl -n vscale-proxy apply -f sqlstorage-volume-claim.yaml -f sqlloadbalancer.yaml

# The secret holds the passwords and the connection string the proxy uses to ask the
# database whether it is idle. Requests to the API therefore never need to carry credentials.
kubectl -n vscale-proxy create secret generic mssql-secret \
  --from-literal=SA_PASSWORD="$SA_PASSWORD" \
  --from-literal=TEST_USER_PASSWORD="$TEST_USER_PASSWORD" \
  --from-literal=DB_CONNECTION_STRING="data source=mssql-service,1433;initial catalog=master;user id=test_user;password=$TEST_USER_PASSWORD;TrustServerCertificate=True"

kubectl -n vscale-proxy apply -f sqldeployment.yaml
kubectl -n vscale-proxy rollout status deploy/mssql-proxy-deployment
kubectl -n vscale-proxy rollout status deploy/mssql-deployment
```

The proxy pod runs as a non-root user and exposes `/health` for its readiness and liveness probes.

## 4. Reach the services from your machine

```bash
minikube service mssql-proxy-service -n vscale-proxy --url
```

It prints two local URLs, **SQL traffic port first, API second**. With the Docker driver on Windows/macOS the
terminal must stay open. Use the API URL with the Postman collection (`../Postman/kubernetes-api-calls.postman_collection.json`)
and the SQL URL's port to connect to the database *through the proxy*.

> `kubectl port-forward` is not suitable for the SQL port: it exits with *"lost connection to pod"* as soon as the
> proxy's listener is briefly closed during a transfer.

## 5. Try it

```bash
API=http://127.0.0.1:<api port>
curl -X POST $API/netproxy/start -H 'Content-Type: application/json' \
     -d '{"forwardIp":"mssql-service","forwardPort":1433,"localPort":4433}'
curl $API/netproxy/status
```

## 6. Run the Kubernetes tests

```bash
export NETPROXY_K8S_TESTS=1 TEST_USER_PASSWORD='<same password>' \
       ClusterAPIport=<api port> ClusterSQLServerPort=<sql port>
dotnet test ../../NetProxy.Tests --filter KubernetesAPITests
```

(Windows reserves some port ranges, for example 58368-58369, the old defaults. If a port cannot be bound, pick another.)

## 7. Clean up

```bash
kubectl delete namespace vscale-proxy
kubectl delete pv mssql-vscale-pv
```
