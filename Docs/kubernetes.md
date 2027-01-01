# Deploy to Kubernetes

This page deploys a Legate application as three pods that find each other and form a cluster. Read [Run on several servers](clustering.md) first for what a cluster needs and how it behaves.

## Prepare the application

```bash
dotnet add package Legate.Cluster.Kubernetes
```

```csharp tab="C#"
using Legate.Cluster;
using Legate.Storage;

builder.Services.AddHealthChecks();
builder.Services.AddLegate(builder.Configuration, legate =>
{
    legate.UsePostgres(builder.Configuration);
    legate.Cluster.UseKubernetes();
    // Agents, tools, a model provider and a workspace runtime as usual.
});
builder.Services.Configure<HostOptions>(options =>
    options.ShutdownTimeout = TimeSpan.FromSeconds(75));

var app = builder.Build();
app.MapHealthChecks("/ready");
```

```fsharp tab="F#"
open Legate.Cluster
open Legate.Storage

builder.Services.AddHealthChecks() |> ignore

builder.Services.AddLegate(
    builder.Configuration,
    fun legate ->
        legate.UsePostgres(builder.Configuration) |> ignore
        legate.Cluster.UseKubernetes() |> ignore
        // Agents, tools, a model provider and a workspace runtime as usual.
)
|> ignore

builder.Services.Configure<HostOptions>(fun (options: HostOptions) ->
    options.ShutdownTimeout <- TimeSpan.FromSeconds 75.0)
|> ignore

let app = builder.Build()
app.MapHealthChecks "/ready" |> ignore
```

Do not leave out `UseKubernetes()`. Without it every pod starts a cluster of its own, reports ready, and nothing warns you.

If `UseLegate` picks a tenant from the signed-in user, keep `/ready` out of it, as shown in [Serve several tenants](tenants.md#bind-the-tenants-and-choose-per-request).

## Let the pods find each other

Pods look for their peers through the Kubernetes API, which needs permission to list pods:

```yaml title="rbac.yaml"
apiVersion: v1
kind: ServiceAccount
metadata:
  name: support-agent
---
apiVersion: rbac.authorization.k8s.io/v1
kind: Role
metadata:
  name: support-agent-peers
rules:
  - apiGroups: [""]
    resources: ["pods"]
    verbs: ["get", "list", "watch"]
---
apiVersion: rbac.authorization.k8s.io/v1
kind: RoleBinding
metadata:
  name: support-agent-peers
subjects:
  - kind: ServiceAccount
    name: support-agent
roleRef:
  apiGroup: rbac.authorization.k8s.io
  kind: Role
  name: support-agent-peers
```

## Deploy

```yaml title="deployment.yaml"
apiVersion: apps/v1
kind: Deployment
metadata:
  name: support-agent
spec:
  replicas: 3
  strategy:
    rollingUpdate:
      maxUnavailable: 1
      maxSurge: 1
  selector:
    matchLabels:
      app: legate
  template:
    metadata:
      labels:
        app: legate
    spec:
      serviceAccountName: support-agent
      terminationGracePeriodSeconds: 90
      containers:
        - name: app
          image: registry.example.com/support-agent:1.0.0
          ports:
            - name: http
              containerPort: 8080
            - name: management
              containerPort: 8558
          env:
            - name: POD_IP
              valueFrom:
                fieldRef:
                  fieldPath: status.podIP
            - name: Legate__Cluster__Mode
              value: Kubernetes
            - name: Legate__Cluster__Roles__0
              value: session
            - name: Legate__Cluster__RemotingPort
              value: "4053"
            - name: Legate__Cluster__MinimumMembers
              value: "2"
            - name: Legate__Cluster__JoinTimeout
              value: 60s
          envFrom:
            - secretRef:
                name: support-agent
          startupProbe:
            httpGet: { path: /ready, port: http }
            periodSeconds: 5
            failureThreshold: 36
          readinessProbe:
            httpGet: { path: /ready, port: http }
            periodSeconds: 10
            failureThreshold: 6
          livenessProbe:
            httpGet: { path: /ready, port: http }
            periodSeconds: 10
            failureThreshold: 18
---
apiVersion: v1
kind: Service
metadata:
  name: support-agent
spec:
  selector:
    app: legate
  ports:
    - port: 80
      targetPort: http
```

The secret holds the connection string and the model key, under the names `Legate__Storage__Postgres__ConnectionString` and, for OpenAI, `Legate__Llm__Providers__openai__ApiKey`.

Some of these values are not optional:

- **`POD_IP`** is the address each pod gives to its peers.
- **`app: legate`** and the port name **`management`** are how pods recognise each other. To use another label, set `KubernetesOptions.PodLabelSelector`. It must match only pods of this deployment.
- **Readiness** waits 60 seconds before it takes a pod out of the service. When a pod is lost, all others report not ready for about 20 seconds, and a stricter probe would take your whole service down.
- **Liveness** restarts a pod that has not been ready for three minutes. A pod that was cut off from the majority needs this, because it does not rejoin by itself.

With more than three replicas, raise the number of pods that must be found before a new cluster forms to more than half of them:

```csharp tab="C#"
legate.Cluster.UseKubernetes(options => options.RequiredContactPoints = 3);
```

```fsharp tab="F#"
legate.Cluster.UseKubernetes(fun options -> options.RequiredContactPoints <- 3) |> ignore
```

## Check the result

```bash
kubectl get pods -l app=legate
```

All three pods show `1/1` once they have formed a cluster. If they stay at `0/1`, see [Troubleshooting](troubleshooting.md#a-cluster-node-never-becomes-ready).

## Protect the internal ports

Ports 4053 and 8558 have no authentication. Only the pods themselves should reach them:

```yaml title="network-policy.yaml"
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
  name: support-agent
spec:
  podSelector:
    matchLabels:
      app: legate
  policyTypes: ["Ingress"]
  ingress:
    - ports:
        - port: 8080
    - from:
        - podSelector:
            matchLabels:
              app: legate
      ports:
        - port: 4053
        - port: 8558
```

This only works if your cluster's network plugin enforces network policies.

## Update

A rolling update works while the Legate version stays the same. To move to another Legate version, see [Upgrades and migrations](upgrading.md).

Workspace files are lost with the pod, unless the workspace folder is on a volume that all pods share.
