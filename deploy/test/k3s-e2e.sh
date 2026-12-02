#!/usr/bin/env bash
# The deployed-stack E2E suite (e2e.sh) against the Helm chart on an on-prem k3s (F-9.1), on this machine: k3s in a
# container (rancher/k3s, with its Traefik ingress), the images from this checkout imported into it, PostgreSQL and an
# S3-compatible store (SeaweedFS) in the cluster, TLS from a throwaway CA, and the chart installed with Helm. The agents
# run in a plain Ubuntu container next to it, trusting that CA, in a throwaway keyring.
#
#   deploy/test/k3s-e2e.sh                     DSX_E2E_LARGE_MB=200 for a quicker run; DSX_E2E_KEEP=1 leaves it running
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
k3s_image=rancher/k3s:v1.34.2-k3s1
helm_image=alpine/helm:3.19.0
node=dsxk3s network=dsxk3s ns=datasynx release=dsx
work="$(mktemp -d)"
case "$(uname -m)" in arm64|aarch64) rid=linux-arm64 darch=aarch64 platform=linux/arm64 ;; *) rid=linux-x64 darch=x86_64 platform=linux/amd64 ;; esac
api=api.datasynx.test web=web.datasynx.test s3=s3.datasynx.test
step() { echo; echo "##### $*"; }
k() { docker exec -i "$node" kubectl "$@"; }
helm() { docker run --rm -i --network "$network" -v "$work/kubeconfig:/root/.kube/config:ro" -v "$root/deploy/helm:/charts:ro" -v "$work:/work:ro" "$helm_image" "$@"; }
# Files the containers wrote as root (the agent build, backups) can't be removed by this user on a Linux host: remove
# them from a container too.
remove_work() {
  rm -rf "$work" 2> /dev/null && return 0
  docker run --rm --platform "$platform" -v "$work:/w" mcr.microsoft.com/dotnet/sdk:10.0-noble find /w -mindepth 1 -delete > /dev/null 2>&1 || true
  rm -rf "$work"
}
cleanup() {
  status=$?
  if [[ $status -ne 0 ]]; then
    k -n "$ns" get pods -o wide 2>&1 || true
    for d in api workers web; do echo "--- $d"; k -n "$ns" logs "deploy/$release-datasynx-$d" --tail=40 2>&1 | grep -v -E "trce|dbug" || true; done
  fi
  if [[ "${DSX_E2E_KEEP:-}" != 1 ]]; then docker rm -f "$node" > /dev/null 2>&1 || true; docker network rm "$network" > /dev/null 2>&1 || true; remove_work
  else echo "Left running: container $node, $work"; fi
  exit $status
}
trap cleanup EXIT

step "Images (from this checkout)"
for t in api workers web; do docker build -q --platform "$platform" -f "$root/deploy/docker/Dockerfile" --target "$t" -t "datasynx/$t:e2e" "$root" > /dev/null; done

step "k3s"
docker rm -f "$node" > /dev/null 2>&1 || true
docker network create "$network" > /dev/null 2>&1 || true
docker run -d --platform "$platform" --name "$node" --hostname "$node" --privileged --network "$network" --tmpfs /run --tmpfs /var/run \
  "$k3s_image" server --tls-san "$node" --disable metrics-server > /dev/null
for _ in $(seq 1 90); do k get nodes 2> /dev/null | grep -q " Ready" && break; sleep 2; done
docker exec "$node" cat /etc/rancher/k3s/k3s.yaml | sed "s#https://127.0.0.1:6443#https://$node:6443#" > "$work/kubeconfig"
docker save datasynx/api:e2e datasynx/workers:e2e datasynx/web:e2e | docker exec -i "$node" ctr images import - > /dev/null
for _ in $(seq 1 90); do k -n kube-system get deploy traefik > /dev/null 2>&1 && break; sleep 2; done
k -n kube-system rollout status deploy/traefik --timeout=300s
node_ip="$(docker inspect -f "{{(index .NetworkSettings.Networks \"$network\").IPAddress}}" "$node")"
traefik_ip="$(k -n kube-system get svc traefik -o jsonpath='{.spec.clusterIP}')"

step "TLS from a throwaway CA; the trust bundle"
(cd "$work"
  openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=DataSynx E2E CA" -keyout ca.key -out ca.crt 2> /dev/null
  openssl req -newkey rsa:2048 -nodes -subj "/CN=$api" -keyout tls.key -out tls.csr 2> /dev/null
  printf 'subjectAltName=DNS:%s,DNS:%s,DNS:%s\nextendedKeyUsage=serverAuth\n' "$api" "$web" "$s3" > ext.cnf
  openssl x509 -req -in tls.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 2 -extfile ext.cnf -out tls.crt 2> /dev/null)
cid="$(docker create datasynx/api:e2e)"; docker cp "$cid:/etc/ssl/certs/ca-certificates.crt" "$work/public-cas.crt" > /dev/null; docker rm "$cid" > /dev/null
cat "$work/public-cas.crt" "$work/ca.crt" > "$work/ca-bundle.crt"
k create namespace "$ns" > /dev/null
k -n "$ns" create secret tls datasynx-tls --cert=/dev/stdin --key=<(cat "$work/tls.key") < "$work/tls.crt" > /dev/null 2>&1 \
  || { docker cp "$work/tls.crt" "$node:/tmp/tls.crt" && docker cp "$work/tls.key" "$node:/tmp/tls.key" && k -n "$ns" create secret tls datasynx-tls --cert=/tmp/tls.crt --key=/tmp/tls.key > /dev/null; }
docker cp "$work/ca-bundle.crt" "$node:/tmp/ca-bundle.crt"
k -n "$ns" create configmap datasynx-ca --from-file=ca-bundle.crt=/tmp/ca-bundle.crt > /dev/null

step "PostgreSQL and SeaweedFS in the cluster"
pg_password="$(openssl rand -hex 16)"; s3_access="dsx$(openssl rand -hex 6)"; s3_secret="$(openssl rand -hex 20)"
k -n "$ns" apply -f - > /dev/null <<EOF
apiVersion: v1
kind: Secret
metadata: { name: test-infra }
stringData:
  POSTGRES_PASSWORD: "$pg_password"
  s3.json: '{"identities":[{"name":"datasynx","credentials":[{"accessKey":"$s3_access","secretKey":"$s3_secret"}],"actions":["Admin","Read","List","Tagging","Write"]}]}'
---
apiVersion: apps/v1
kind: Deployment
metadata: { name: postgres }
spec:
  selector: { matchLabels: { app: postgres } }
  template:
    metadata: { labels: { app: postgres } }
    spec:
      containers:
        - name: postgres
          image: postgres:18.6
          env:
            - { name: POSTGRES_USER, value: datasynx }
            - { name: POSTGRES_DB, value: datasynx }
            - { name: POSTGRES_PASSWORD, valueFrom: { secretKeyRef: { name: test-infra, key: POSTGRES_PASSWORD } } }
          ports: [{ containerPort: 5432 }]
          readinessProbe: { exec: { command: [pg_isready, -U, datasynx] }, periodSeconds: 3 }
---
apiVersion: v1
kind: Service
metadata: { name: postgres }
spec: { selector: { app: postgres }, ports: [{ port: 5432 }] }
---
apiVersion: apps/v1
kind: Deployment
metadata: { name: seaweedfs }
spec:
  selector: { matchLabels: { app: seaweedfs } }
  template:
    metadata: { labels: { app: seaweedfs } }
    spec:
      containers:
        - name: seaweedfs
          image: chrislusf/seaweedfs:4.52
          args: ["server", "-dir=/data", "-master.volumeSizeLimitMB=512", "-volume.max=32", "-s3", "-s3.port=8333", "-s3.config=/etc/seaweedfs/s3.json", "-ip.bind=0.0.0.0"]
          ports: [{ containerPort: 8333 }, { containerPort: 9333 }]
          volumeMounts: [{ name: config, mountPath: /etc/seaweedfs }]
      volumes: [{ name: config, secret: { secretName: test-infra, items: [{ key: s3.json, path: s3.json }] } }]
---
apiVersion: v1
kind: Service
metadata: { name: seaweedfs }
spec: { selector: { app: seaweedfs }, ports: [{ name: s3, port: 8333 }, { name: master, port: 9333 }] }
---
apiVersion: networking.k8s.io/v1
kind: Ingress
metadata: { name: seaweedfs }
spec:
  ingressClassName: traefik
  tls: [{ hosts: ["$s3"], secretName: datasynx-tls }]
  rules:
    - host: "$s3"
      http: { paths: [{ path: /, pathType: Prefix, backend: { service: { name: seaweedfs, port: { name: s3 } } } }] }
EOF
k -n "$ns" rollout status deploy/postgres --timeout=300s
k -n "$ns" rollout status deploy/seaweedfs --timeout=300s
for _ in $(seq 1 60); do
  k -n "$ns" exec deploy/seaweedfs -- sh -c "echo 's3.bucket.create -name datasynx' | weed shell -master=localhost:9333" > /dev/null 2>&1 \
    && k -n "$ns" exec deploy/seaweedfs -- sh -c "echo s3.bucket.list | weed shell -master=localhost:9333" 2> /dev/null | grep -qw datasynx && break
  sleep 2
done

step "The chart"
keyring="$(python3 -I -c 'import json,sys; print(json.dumps({"active":"e2e","keys":{"e2e":sys.argv[1]}}))' "$(openssl rand -base64 32)")"
k -n "$ns" create secret generic datasynx-secrets \
  --from-literal=database-connection-string="Host=postgres;Database=datasynx;Username=datasynx;Password=$pg_password" \
  --from-literal=keyring-json="$keyring" > /dev/null
cat > "$work/values.yaml" <<EOF
image: { registry: "", tag: e2e, pullPolicy: Never }
hosts: { api: $api, web: $web }
storageOrigins: [https://$s3]
existingSecret: datasynx-secrets
trustedProxies: [10.42.0.0/16]
email: { host: 127.0.0.1, port: 2525 }
extraEnv: [{ name: Email__Smtp__Security, value: None }]
customCA: { configMap: datasynx-ca }
hostAliases: [{ ip: "$traefik_ip", hostnames: [$s3] }]
ingress: { className: traefik, tls: { enabled: true, secretName: datasynx-tls } }
EOF
helm upgrade --install "$release" /charts/datasynx -n "$ns" -f /work/values.yaml --wait --timeout 10m

step "Storage: add-store (probed, settings inline, credentials on stdin) and the default profile"
workers="deploy/$release-datasynx-workers"
printf '{"access_key_id":"%s","secret_access_key":"%s"}' "$s3_access" "$s3_secret" \
  | k -n "$ns" exec -i "$workers" -- ./DataSynx.Workers add-store --id bundled --provider s3 --name "In-cluster store" \
      --settings-json "{\"bucket\":\"datasynx\",\"service_url\":\"https://$s3\",\"force_path_style\":true}" --credentials /dev/stdin
k -n "$ns" exec "$workers" -- ./DataSynx.Workers set-default-profile --id main --store bundled

step "The agent (self-contained, $rid)"
(cd "$root" && git ls-files -z -co --exclude-standard | COPYFILE_DISABLE=1 tar --no-xattrs --null -T - -cf -) \
  | docker run --rm -i --platform "$platform" -v "$work:/out" -v datasynx-nuget:/root/.nuget/packages mcr.microsoft.com/dotnet/sdk:10.0-noble bash -euo pipefail -c "
      mkdir /w && tar -C /w -xf -
      dotnet publish /w/src/DataSynx.Agent/DataSynx.Agent.csproj -c Release -r $rid --self-contained -o /out/agent -nologo -v q" > /dev/null

step "E2E"
mkdir -p "$work/hooks"
cat > "$work/hooks/confirm.sh" <<EOF
#!/bin/sh
exec docker exec $node kubectl -n $ns exec deploy/postgres -- psql -U datasynx -d datasynx -v ON_ERROR_STOP=1 -c "UPDATE accounts SET email_verified_at = now() WHERE email_normalized = '\$EMAIL'"
EOF
cat > "$work/hooks/stop-api.sh" <<EOF
#!/bin/sh
docker exec $node kubectl -n $ns scale deploy/$release-datasynx-api --replicas=0 && \
docker exec $node kubectl -n $ns wait --for=delete pod -l app.kubernetes.io/component=api --timeout=120s
EOF
printf '#!/bin/sh\nexec docker exec %s kubectl -n %s scale deploy/%s-datasynx-api --replicas=2\n' "$node" "$ns" "$release" > "$work/hooks/start-api.sh"
chmod +x "$work"/hooks/*.sh
docker run --rm --platform "$platform" --network "$network" --add-host "$api:$node_ip" --add-host "$web:$node_ip" --add-host "$s3:$node_ip" \
  -v /var/run/docker.sock:/var/run/docker.sock -v "$work:/work" \
  -v "$root/deploy/test:/tests:ro" -v "$root/scripts/with-keyring.sh:/usr/local/bin/with-keyring.sh:ro" \
  -e DSX_E2E_API="https://$api" -e DSX_E2E_WEB="https://$web" -e DSX_E2E_AGENT=/work/agent/DataSynx.Agent \
  -e DSX_E2E_CONFIRM=/work/hooks/confirm.sh -e DSX_E2E_STOP_API=/work/hooks/stop-api.sh -e DSX_E2E_START_API=/work/hooks/start-api.sh \
  -e DSX_E2E_LARGE_MB="${DSX_E2E_LARGE_MB:-1024}" -e DSX_E2E_DIR=/root/e2e \
  ubuntu:24.04 bash -euo pipefail -c "
    apt-get update -qq > /dev/null
    DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends ca-certificates curl openssl dbus gnome-keyring libicu74 > /dev/null
    cp /work/ca.crt /usr/local/share/ca-certificates/datasynx-e2e.crt && update-ca-certificates > /dev/null
    curl -fsSL https://download.docker.com/linux/static/stable/$darch/docker-28.5.2.tgz | tar -xz -C /tmp && mv /tmp/docker/docker /usr/local/bin/
    with-keyring.sh /tests/e2e.sh"
