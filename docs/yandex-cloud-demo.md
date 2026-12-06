# Yandex Cloud: k3s, GitHub runner и production

Production TeamMemory работает на одной VM в Yandex Cloud под управлением
**k3s**. Minikube не используется: регламент допускает «minikube или Yandex
Cloud», а production размещён в Yandex Cloud.

## Ресурсы

| Ресурс | Значение |
| --- | --- |
| VM | `teammemory-demo` |
| Зона | `ru-central1-d` |
| Публичный IP | `81.26.181.247` (статический) |
| Домен Mini App | `https://81-26-181-247.sslip.io` |
| Webhook | `https://teammemory-webhook.grishuna0806.workers.dev/webhook` |
| SSH | `ssh -i ~/.ssh/id_ed25519 yc-user@81.26.181.247` |
| Security group | `teammemory-sg` (22, 80, 443, egress any) |
| Диск | 40 GB network-HDD |
| RAM / CPU | 8 GB / 4 vCPU, 100% core fraction |

Квоты `compute.instanceCores.count.ru-central1-d` и
`compute.hddDisks.size.ru-central1-d` были увеличены через Yandex Quota Manager.
Если создаётся новая VM в другом облаке, квоты нужно запросить отдельно.

## Схема

```text
Telegram -> Cloudflare Worker -> https://81-26-181-247.sslip.io/api/telegram/webhook
                                     |
                                   Caddy (hostPort 80/443)
                                   /      |        \
                              frontend  dashboard  ingestion
                                           |           |
                                        RabbitMQ <-----+
                                           |
                                        analytics -> PostgreSQL
```

Caddy работает как Deployment с `hostPort` 80/443. Traefik и servicelb в k3s
отключены, чтобы не занимать эти порты. TLS-сертификат Caddy хранит в PVC
`caddy-data`.

## 1. Подготовка VM

```bash
sudo apt-get update
sudo apt-get install -y curl ca-certificates
```

Проверить диск после увеличения:

```bash
lsblk
df -h /
```

Если root-раздел не вырос автоматически, расширить его средствами
`growpart`/`resize2fs` для используемой ФС.

## 2. Установка k3s

```bash
curl -sfL https://get.k3s.io | \
  sudo INSTALL_K3S_EXEC="--disable traefik --disable servicelb" sh -
```

Проверка:

```bash
sudo k3s kubectl get nodes
sudo k3s kubectl get storageclass
```

Должен быть `local-path` (или другой default StorageClass). Kubeconfig:
`/etc/rancher/k3s/k3s.yaml`.

Не открывайте 6443 в интернет. Self-hosted runner работает на этой же VM и
использует локальный kubeconfig.

## 3. GitHub self-hosted runner

Создать отдельного пользователя, например `gh-runner`. Установить runner по
инструкции GitHub (Settings → Actions → Runners → New self-hosted runner) с
метками:

```text
self-hosted, linux, x64, teammemory-k8s
```

Runner нужен только для production deploy. PR из форков на нём не запускаются.
Docker socket ему не нужен. Kubeconfig:

```bash
sudo install -d -o gh-runner -g gh-runner -m 700 /home/gh-runner/.kube
sudo install -o gh-runner -g gh-runner -m 600 \
  /etc/rancher/k3s/k3s.yaml /home/gh-runner/.kube/config
```

Затем kubeconfig нужно положить в GitHub Secret `K8S_KUBECONFIG` (содержимое
файла, не путь). Workflow пишет его во временный файл и удаляет после job.

После регистрации runner’а включить production job:

```text
Settings -> Secrets and variables -> Actions -> Variables
K8S_PRODUCTION_ENABLED = true
```

Пока переменная не включена, release проверяет образы в k3d, но production job
пропускается.

## 4. Секреты

Скопировать шаблон вне Git:

```bash
install -d -m 700 .local
cp deploy/k8s/secret.env.example .local/k8s.env
chmod 600 .local/k8s.env
```

Заполнить:

- `POSTGRES_USER`, `POSTGRES_PASSWORD`;
- `RABBITMQ_DEFAULT_USER`, `RABBITMQ_DEFAULT_PASS`, `RABBITMQ_ERLANG_COOKIE`;
- `TELEGRAM_BOT_TOKEN`, `TELEGRAM_WEBHOOK_SECRET`;
- `LLM_API_KEY`;
- `ACME_EMAIL`.

Создать namespace и Secret:

```bash
python deploy/k8s/release.py secrets --mode production --file .local/k8s.env
```

Команда сама раскладывает env-поля в `ConnectionStrings__*`,
`TelegramWebhook__SecretToken`, `LlmApi__ApiKey` и остальные ключи, которые
ожидают поды. Повторный запуск не перезаписывает Secret без `--replace`.

Если GHCR-образы приватные, создать `ghcr-pull` Secret или добавить GitHub
Secret `GHCR_TOKEN` с правом `read:packages`.

## 5. Переезд с Docker Compose

Production Compose-файлы удалены из ветки `kuber-deploy`. Backup нужно сделать
**на старом checkout до перехода** на эту ветку:

1. Сделать backup PostgreSQL:
   ```bash
   mkdir -p backups/$(date -u +%Y%m%dT%H%M%SZ)
   docker compose --env-file .env.production -f docker-compose.production.yml \
     exec -T postgres pg_dump -U "$POSTGRES_USER" -d analytics -Fc > backups/.../analytics.dump
   ```
2. Остановить Compose:
   ```bash
   sudo docker compose --env-file .env.production -f docker-compose.production.yml down
   ```
3. Переключиться на `kuber-deploy` и запустить production deploy из GitHub Release.
4. После успешного smoke и проверки данных старые volumes можно удалить.

Новая K8s-база начинает с чистой схемы. Старые данные остаются в backup и
Docker volumes до момента, когда вы явно решите их удалить.

## 6. Telegram и DNS

- A-запись `81-26-181-247.sslip.io` уже указывает на статический IP.
- Cloudflare Worker продолжает принимать Telegram webhook и передавать его на
  `/api/telegram/webhook`.
- Dashboard в production получает `hostAliases` для `api.telegram.org`
  (`149.154.167.220`), потому что с VM прямой DNS Telegram Bot API не работает.
- Webhook регистрируется вручную, как и раньше:
  ```bash
  kubectl -n teammemory exec deployment/ingestion -- \
    dotnet IngestionService.dll --register-telegram-webhook
  ```

## 7. Проверка

```bash
kubectl -n teammemory get pods,deployments,statefulsets,jobs,svc,pvc
kubectl -n teammemory exec rabbitmq-0 -- \
  rabbitmqctl -q list_queues name consumers messages_ready
curl -fsS https://81-26-181-247.sslip.io/health
```

Smoke и rollback выполняются автоматически в Release workflow. Ручной запуск:

```bash
python deploy/k8s/release.py smoke --mode cd-test --context k3d-teammemory-cd
python deploy/k8s/release.py rollback --mode production
```

## 8. Логи и диагностика

```bash
kubectl -n teammemory logs deployment/ingestion --tail=200
kubectl -n teammemory logs deployment/analytics --tail=200
kubectl -n teammemory logs deployment/dashboard --tail=200
kubectl -n teammemory logs deployment/caddy --tail=200
kubectl -n teammemory get events --sort-by=.lastTimestamp
```

## 9. Остановка на ночь

```bash
yc compute instance stop --name teammemory-demo
```

Останавливаются CPU/RAM; диск и статический IP продолжают тарифицироваться.
После `start` k3s и runner поднимаются автоматически как systemd-сервисы.
