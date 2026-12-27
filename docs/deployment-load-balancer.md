# Triển khai và demo Load Balancer

Hướng dẫn chạy **thử nghiệm** trên lb1/lb2 tại `127.0.0.1:8088`. Không bước nào đụng tới website production,
DNS, chứng chỉ hay SSH tunnel.

Thay `<user>`, `<ip-lb1>`, `<ip-lb2>` bằng giá trị của bạn. Nhãn **[...]** cho biết lệnh chạy ở máy nào.

## 1. Build image

**[Windows local, PowerShell, thư mục gốc repo]**

Tạo khóa ký cookie. Dùng đúng một khóa cho cả hai LB và giữ kín:

```powershell
$b = New-Object byte[] 48; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b)
```

Tạo file cấu hình, rồi mở `.env.lb` điền `LB_AFFINITY_KEY` (và `GOOGLE_CLIENT_ID`, `GIPHY_API_KEY` nếu cần):

```powershell
Copy-Item .env.lb.example .env.lb
```

Build trên máy dev, vì 1 GB RAM của LB không đủ để build React và .NET:

```powershell
docker compose --env-file .env.lb -f docker-compose.lb.yml build
```

Đóng gói image thành một file. Dùng `-o`, không dùng `>`, vì PowerShell làm hỏng dữ liệu nhị phân:

```powershell
docker save chatapp-lb:local -o chatapp-lb.tar
```

Chép image và cấu hình lên lb1 (tạo thư mục trước):

```powershell
ssh <user>@<ip-lb1> "mkdir -p ~/chatapp-lb/lb-runtime"
scp chatapp-lb.tar docker-compose.lb.yml .env.lb <user>@<ip-lb1>:~/chatapp-lb/
```

Lặp lại hai lệnh cuối với `<ip-lb2>`, rồi xóa `chatapp-lb.tar` ở máy local.

## 2. Chạy trên từng LB

**[lb1, rồi làm y hệt trên lb2]**

Kiểm tra ba tunnel còn sống trước khi chạy LB (chỉ đọc, không thay đổi gì):

```bash
for p in 9001 9002 9003; do curl -s -o /dev/null -w "$p %{http_code}\n" http://127.0.0.1:$p/health/ready; done
```

Vào thư mục, giới hạn quyền đọc file chứa khóa. Trên **lb2**, sửa `LB_NODE_ID=lb2` trong `.env.lb`:

```bash
cd ~/chatapp-lb && chmod 600 .env.lb
```

Nạp image rồi khởi động. `--no-build` để chắc chắn không build trên VM:

```bash
docker load -i chatapp-lb.tar && rm chatapp-lb.tar
docker compose --env-file .env.lb -f docker-compose.lb.yml up -d --no-build
```

Kiểm tra: `live` và `ready` phải trả 200, log phải báo ba backend Healthy:

```bash
curl -i http://127.0.0.1:8088/lb/health/live
curl -i http://127.0.0.1:8088/lb/health/ready
docker compose --env-file .env.lb -f docker-compose.lb.yml logs --tail 20
```

## 3. Xem trạng thái

**[lb1]** Trạng thái, bộ đếm và circuit của từng backend:

```bash
curl -s http://127.0.0.1:8089/lb/status | python3 -m json.tool
```

**[Windows local]** Xem giao diện và trạng thái từ máy mình qua SSH tunnel riêng, không mở cổng ra Internet:

```powershell
ssh -L 8088:127.0.0.1:8088 -L 8089:127.0.0.1:8089 <user>@<ip-lb1>
```

Giữ cửa sổ đó, rồi mở `http://localhost:8088` và `http://localhost:8089/lb/status`.

> **Đăng nhập sẽ báo 403, và đó là đúng.** ChatApp chỉ chấp nhận origin trong `Cors:AllowedOrigins` và bản
> Production bắt buộc HTTPS. Demo chat bằng trình duyệt thì chạy ở local (mục 6).

## 4. Đổi cấu hình khi đang chạy

**[lb1]** LB theo dõi file `lb-runtime/loadbalancer.json`. Chỉ cần ghi phần muốn thay đổi; có hiệu lực sau
khoảng 4 giây, không cần khởi động lại. Cấu hình sai bị từ chối và ghi log, LB giữ cấu hình cũ.

```bash
cat > lb-runtime/loadbalancer.json <<'JSON'
{ "LoadBalancer": { "Algorithm": "RoundRobin" } }
JSON
```

Giá trị `Algorithm`: `RoundRobin`, `WeightedRoundRobin`, `LeastConnections`, `WeightedLeastConnections`,
`Random`, `PowerOfTwoChoices`.

Mỗi LB có file riêng, nhớ sửa trên cả hai. Muốn về mặc định thì ghi `{}` vào file. `Listen`, `AdminListen`,
`StaticRoot`, `MaxConnections`, `ConnectSeconds` và `ShutdownSeconds` cần khởi động lại.

## 5. Demo trên lb1

Lệnh đếm dùng chung: gửi 30 request và đếm backend trả lời. `/api/conversations` trả 401 vì chưa đăng nhập,
nhưng header vẫn cho biết backend nào xử lý:

```bash
count() { for i in $(seq ${1:-30}); do curl -s -o /dev/null -D - http://127.0.0.1:8088/api/conversations | grep -i x-server-instance; done | sort | uniq -c; }
```

**Demo 1 - Round Robin.** Đặt `Algorithm` là `RoundRobin` như mục 4, chờ 5 giây, chạy `count`. Mong đợi 10/10/10.

**Demo 2 - Weighted Round Robin.** Ghi file sau, chờ 5 giây, chạy `count 30`. Mong đợi 15/9/6:

```bash
cat > lb-runtime/loadbalancer.json <<'JSON'
{ "LoadBalancer": { "Algorithm": "WeightedRoundRobin",
  "Backends": { "chat2": { "Weight": 5 }, "chat3": { "Weight": 3 }, "chat4": { "Weight": 2 } } } }
JSON
```

**Demo 3 - Least Connections.** Cần request có độ dài khác nhau, nên demo bằng test tự động ở local:

```powershell
dotnet test ChatApp.LoadBalancer.Tests --filter "FullyQualifiedName~connections" --logger "console;verbosity=normal"
```

**Demo 4 - Rút một backend an toàn (draining).** Backend không nhận phiên mới, phiên cũ vẫn chạy:

```bash
cat > lb-runtime/loadbalancer.json <<'JSON'
{ "LoadBalancer": { "Backends": { "chat3": { "Draining": true } } } }
JSON
```

**Demo 5 - Backend sập và tự phục hồi.** Chạy `watch` ở một cửa sổ trên lb1 để theo dõi:

```bash
watch -n1 "curl -s http://127.0.0.1:8089/lb/status | python3 -c \"import json,sys; [print(b['id'], b['health'], b['circuit'], b['totalRequests']) for b in json.load(sys.stdin)['backends']]\""
```

**[chat3]** Dừng API trên chat3. Chỉ làm khi chắc chắn không ai đang dùng máy này; tìm đúng tên container bằng
`docker ps` trước, và không làm trên máy `chat` (production):

```bash
docker stop <container-api>
```

Sau tối đa khoảng 18 giây chat3 thành `Unhealthy`; chạy `count` thấy chỉ còn hai backend. Bật lại:

```bash
docker start <container-api>
```

Khi API trả lời lại, chat3 qua `Recovering` rồi `Healthy` và nhận request trở lại.

Tự chuyển giữa lb1 và lb2: xem mục 10. Auto scaling chưa có.

## 6. Demo chat realtime ở local

**[Windows local]** Cần PostgreSQL (đã migrate) và Redis local. Mở mỗi ChatApp trong một cửa sổ PowerShell
riêng, cổng 9001, 9002, 9003, với cùng database, Redis và khóa JWT:

```powershell
$env:ASPNETCORE_ENVIRONMENT="Development"; $env:ASPNETCORE_URLS="http://127.0.0.1:9001"
$env:Redis__Enabled="true"; $env:Redis__ChannelPrefix="lb-demo"; $env:ConnectionStrings__Redis="127.0.0.1:6379"
$env:Runtime__Role="api"; $env:Cors__AllowedOrigins__0="http://localhost:8088"
dotnet run --project ChatApp --no-launch-profile
```

Mở thêm một cửa sổ với `$env:Runtime__Role="worker"` và cổng 9004. Thiếu worker thì tin nhắn không được
phát realtime.

Build frontend rồi chạy LB:

```powershell
cd chat-app-web; $env:VITE_API_BASE_URL="/api"; npm run build; cd ..
$env:LoadBalancer__StaticRoot="$PWD\chat-app-web\dist"; $env:LoadBalancer__Affinity__Key="local-demo-only-key-0123456789abcdef"
dotnet run --project ChatApp.LoadBalancer --no-launch-profile
```

Mở `http://localhost:8088` bằng hai trình duyệt khác nhau, đăng nhập hai tài khoản và chat.
`http://localhost:8089/lb/status` cho thấy `activeWebSockets` nằm trên hai backend khác nhau. Tắt một cửa sổ
API: trình duyệt tự kết nối lại sang backend khác.

## 7. Dừng và rollback

**[lb1, lb2]** Dừng LB. Website production không đi qua LB này nên không bị ảnh hưởng:

```bash
docker compose --env-file .env.lb -f docker-compose.lb.yml down
```

Để quay về bản cũ, hãy gắn tag riêng cho mỗi bản build (ví dụ `LB_VERSION=v2` trong `.env.lb` trước khi
build). Rollback là đổi `LB_VERSION` về tag cũ rồi chạy lại lệnh `up -d --no-build`.

## 8. Chạy test

**[Windows local]** Phần lớn test không cần gì thêm. Test cụm ChatApp thật cần PostgreSQL và Redis dành riêng
cho test (nó tự tạo và xóa database `chatapp_test_*`); thiếu hai biến này thì test được báo Skipped:

```powershell
$env:CHATAPP_TEST_POSTGRES="Host=127.0.0.1;Port=5432;Database=postgres;Username=postgres;Password=..."
$env:CHATAPP_TEST_REDIS="127.0.0.1:6379"
dotnet test ChatApp.LoadBalancer.Tests
```

## 9. Sự cố thường gặp

| Hiện tượng | Nguyên nhân và cách xử lý |
|---|---|
| Container thoát ngay, log `Invalid LoadBalancer configuration` | Log ghi rõ mục sai; thường là khóa ngắn hơn 32 byte |
| `failover.lastError` có `LinkedAuthorizationFailed` | Thiếu quyền trên một tài nguyên gắn với card mạng: xem mục 10.1 |
| Mọi request 503 | Không backend nào healthy: xem `lastCheckError` trong `/lb/status` |
| `lastCheckError` là `ConnectionError` | SSH tunnel trên LB không chạy |
| `lastCheckError` là `ResponseEnded` hoặc `Unknown` | Tunnel sống nhưng API phía sau đã chết |
| Mọi backend cùng `HTTP 503` | PostgreSQL hoặc Redis trên `chat`, hoặc tunnel từ backend tới đó |
| `lastCheckError` là `timeout` | Backend hoặc database quá chậm; có thể tăng `HealthCheck:TimeoutSeconds` (phải nhỏ hơn interval) |
| SignalR báo 404 rồi kết nối lại liên tục | Cookie affinity không được gửi lên, hoặc khóa hai LB khác nhau |

## 10. HTTPS và tự chuyển IP giữa lb1, lb2

Cần có trước: IP public `chat-vip`, ip-config tên `vip` trên cả hai card mạng, và IP phụ đã khai báo trong
Ubuntu (`/etc/netplan/60-vip.yaml`).

### 10.1. Quyền Azure và cổng

**[Azure Cloud Shell, Bash]** Lấy lại id của các tài nguyên (chỉ đọc). Phải in ra đủ 9 dòng, không dòng nào trống:

```bash
nic() { az vm list --query "[?name=='$1'].networkProfile.networkInterfaces[0].id | [0]" -o tsv; }
N1=$(nic lb1); N2=$(nic lb2); VIP=$(az network public-ip list --query "[?name=='chat-vip'].id | [0]" -o tsv)
S1=$(az network nic show --ids $N1 --query "ipConfigurations[0].subnet.id" -o tsv); G1=$(az network nic show --ids $N1 --query networkSecurityGroup.id -o tsv)
S2=$(az network nic show --ids $N2 --query "ipConfigurations[0].subnet.id" -o tsv); G2=$(az network nic show --ids $N2 --query networkSecurityGroup.id -o tsv)
E1=$(az network nic show --ids $N1 --query "ipConfigurations[0].publicIPAddress.id" -o tsv); E2=$(az network nic show --ids $N2 --query "ipConfigurations[0].publicIPAddress.id" -o tsv)
printf '%s\n' "$N1" "$N2" "$VIP" "$S1" "$S2" "$G1" "$G2" "$E1" "$E2" | cut -d/ -f5-
```

Tạo một quyền chỉ đủ để chuyển IP, rồi cấp cho hai LB trên đúng 9 tài nguyên đó. Có cả IP SSH của
hai máy (`E1`, `E2`), vì Azure kiểm tra quyền trên mọi thứ gắn vào card mạng mỗi lần ghi:

```bash
A=$(echo $N1 | cut -d/ -f1-5); B=$(echo $N2 | cut -d/ -f1-5)
az role definition create -o none --role-definition "{\"Name\":\"ChatApp VIP Mover\",\"Description\":\"Move the shared public IP between lb1 and lb2\",\"AssignableScopes\":[\"$A\",\"$B\"],\"Actions\":[\"Microsoft.Network/networkInterfaces/read\",\"Microsoft.Network/networkInterfaces/write\",\"Microsoft.Network/publicIPAddresses/read\",\"Microsoft.Network/publicIPAddresses/join/action\",\"Microsoft.Network/virtualNetworks/subnets/join/action\",\"Microsoft.Network/networkSecurityGroups/join/action\"]}"
P1=$(az vm identity assign -g $(basename $A) -n lb1 --query systemAssignedIdentity -o tsv)
P2=$(az vm identity assign -g $(basename $B) -n lb2 --query systemAssignedIdentity -o tsv)
sleep 60
for p in $P1 $P2; do for r in $N1 $N2 $VIP $S1 $S2 $G1 $G2 $E1 $E2; do
  az role assignment create --assignee-object-id $p --assignee-principal-type ServicePrincipal --role "ChatApp VIP Mover" --scope $r -o none && echo ok
done; done
```

Phải thấy 18 chữ `ok`. Báo không tìm thấy role thì chờ một phút rồi chạy lại vòng `for`.

Mở cổng 80 và 443 trên hai LB. Không mở 8080, 8088, 8089:

```bash
for g in $G1 $G2; do az network nsg rule create -g $(echo $g | cut -d/ -f5) --nsg-name $(basename $g) -n AllowWeb --priority 410 --access Allow --protocol Tcp --destination-port-ranges 80 443 -o none && echo ok; done
```

Gắn tên miền miễn phí vào IP chung, rồi in ra tên đầy đủ và IP:

```bash
az network public-ip update --ids $VIP --dns-name <ten> --query "{ten:dnsSettings.fqdn, ip:ipAddress}" -o table
```

In các dòng cấu hình cho từng máy:

```bash
IP=$(az network public-ip show --ids $VIP --query ipAddress -o tsv)
show() { printf 'LB_LISTEN=http://0.0.0.0:80\nLB_HTTPS_LISTEN=https://0.0.0.0:443\nLB_CERT_NAME=chatapp\nLB_VIP_URL=http://%s\nLB_VIP_ID=%s\nLB_IP_CONFIG_ID=%s\nLB_PEER_IP_CONFIG_ID=%s\n' $IP $VIP $1/ipConfigurations/vip $2/ipConfigurations/vip; }
echo "--- lb1"; show $N1 $N2; echo "--- lb2"; show $N2 $N1
```

### 10.2. Cài bản mới

**[Windows local]** Build và đóng gói lại như mục 1, rồi chép `chatapp-lb.tar` và `docker-compose.lb.yml` lên
hai máy. Không chép đè `.env.lb` trên máy.

**[lb1, lb2]** Sửa `~/chatapp-lb/.env.lb`: thay dòng `LB_LISTEN` cũ và thêm các dòng vừa in của đúng máy đó.
Giữ nguyên `LB_AFFINITY_KEY`. Rồi khởi động:

```bash
cd ~/chatapp-lb && mkdir -p lb-acme && docker load -i chatapp-lb.tar && rm chatapp-lb.tar
docker compose --env-file .env.lb -f docker-compose.lb.yml up -d --no-build
```

Lúc này `ready` là `false` vì chưa có chứng chỉ, và hai máy chưa chuyển IP cho nhau. Như vậy là đúng.

### 10.3. Chứng chỉ

**[Máy đang giữ IP chung]** Xin chứng chỉ Let's Encrypt. LB tự nhận chứng chỉ trong khoảng 30 giây:

```bash
sudo apt-get update && sudo apt-get install -y certbot
sudo certbot certonly --webroot -w ~/chatapp-lb/lb-acme --cert-name chatapp -d <ten-mien-day-du>
```

Chép sang máy kia. Gói này chứa khóa riêng, nên xóa ngay sau khi chép:

```bash
sudo tar -C /etc -czf ~/le.tgz letsencrypt && sudo chown $USER ~/le.tgz && chmod 600 ~/le.tgz
```

**[Windows local]** Chuyển qua máy mình rồi lên máy kia:

```powershell
scp -i <key-may-giu-ip> <user>@<ip-may-giu-ip>:le.tgz .
scp -i <key-may-kia> le.tgz <user>@<ip-may-kia>:
Remove-Item le.tgz
```

**[Máy kia]** Cài certbot để nó tự gia hạn khi máy này giữ IP, rồi giải nén:

```bash
sudo apt-get update && sudo apt-get install -y certbot
sudo tar -C /etc -xzf ~/le.tgz && rm ~/le.tgz
```

**[Máy giữ IP]** Xóa gói: `rm ~/le.tgz`. Chỉ máy đang giữ IP gia hạn được, nên sau mỗi lần gia hạn phải chép lại.
Ngày hết hạn của từng máy nằm ở `certificateExpiresAt` trong `/lb/status`.

### 10.4. Kiểm tra và demo

**[lb1, lb2]** `ready` phải là `true`; `failover.state` là `Active` ở một máy và `Standby` ở máy kia, `lastError` trống:

```bash
curl -s http://127.0.0.1:8089/lb/status | python3 -c "import json,sys; s=json.load(sys.stdin); print(s['node'], s['ready'], s['certificateExpiresAt'], s['failover'])"
```

**[Windows local]** Theo dõi máy nào đang trả lời, mỗi giây một dòng:

```powershell
while ($true) { "$(Get-Date -Format HH:mm:ss) $(curl.exe -s -m 2 -D - -o NUL https://<ten-mien-day-du>/lb/health/ready | Select-String 'X-LB-Node')"; Start-Sleep 1 }
```

**[Máy Active]** Dừng LB. Sau một lúc, cửa sổ trên phải hiện tên máy kia; số giây trống là thời gian gián đoạn thật:

```bash
docker compose --env-file .env.lb -f docker-compose.lb.yml stop
```

Chạy lại bằng `start` thay cho `stop`; máy này sẽ thành `Standby`.

Tắt tính năng: để trống `LB_VIP_ID` trong `.env.lb` rồi `up -d --no-build`. Khi cập nhật LB, hãy làm máy `Standby` trước.

### 10.5. Trước khi cho người dùng vào

- `PUBLIC_ORIGIN` trên chat2, chat3, chat4 và worker trên `chat` phải là `https://<ten-mien-day-du>`, và thêm
  địa chỉ này vào Authorized JavaScript origins của Google. Website cũ dùng chung worker nên link trong email
  cũng đổi theo.
- Backend phải tin header của LB (`ReverseProxy__KnownProxies__0`). Kiểm tra: lệnh sau phải trả `401`. Trả `307`
  nghĩa là backend chưa tin LB:

```bash
curl -s -o /dev/null -w '%{http_code}\n' https://<ten-mien-day-du>/api/conversations
```
