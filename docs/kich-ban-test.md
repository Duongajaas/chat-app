# Kịch bản test Load Balancer

Web: https://duychat.koreacentral.cloudapp.azure.com

Làm theo thứ tự. Bài 5 và 6 làm web gián đoạn hoặc bớt máy, chỉ chạy khi không có người dùng thật.

| Bài | Chứng minh | Đã đo ngày 27/12/2026 |
|---|---|---|
| 1 | Chat chạy được qua LB | Đăng nhập và gửi ảnh được (thử tay ngày 28/12/2026) |
| 2 | Tải chia đều (Round Robin) | 10/10/10 trên lb2 |
| 3 | Tránh máy đang bận (Least Connections) | chat2 có 1 WebSocket: 0/14/16 |
| 4 | Chia theo trọng số | 5/3/2 ở local |
| 5 | Một backend chết, web vẫn chạy | Local: 8.555 request, 1 lỗi |
| 6 | Một LB chết, máy kia tự thay | lb2 chết: lb1 thay sau 17,5 giây. lb1 chết: lb2 thay sau 30,6 giây (Azure từ chối lần đầu, xem bài 6) |

## Chuẩn bị

**[Windows, PowerShell, cửa sổ A]** Xem LB nào đang trả lời, mỗi giây một dòng. Để chạy suốt buổi:

```powershell
while ($true) { "$(Get-Date -Format HH:mm:ss) $(curl.exe -s -m 2 -D - -o NUL https://duychat.koreacentral.cloudapp.azure.com/lb/health/ready | Select-String 'X-LB-Node')"; Start-Sleep 1 }
```

Máy hiện ra (lb1 hoặc lb2) là **máy chính**. Các bài 2, 3, 4 làm trên máy này.

**[SSH vào máy chính, cửa sổ B]** Tạo lệnh `count`: gửi 30 request rồi đếm máy nào trả lời. Mở cửa sổ mới thì
phải dán lại:

```bash
cd ~/chatapp-lb
count() { for i in $(seq 30); do curl -s -o /dev/null -D - https://duychat.koreacentral.cloudapp.azure.com/api/conversations | grep -i x-server-instance; done | sort | uniq -c; }
```

**[SSH vào máy chính, cửa sổ C]** Bảng trạng thái backend, tự cập nhật mỗi giây. Các cột: tên, sức khỏe, số WebSocket
đang mở, tổng request:

```bash
watch -n1 "curl -s http://127.0.0.1:8089/lb/status | python3 -c \"import json,sys; [print(b['id'], b['health'], b['activeWebSockets'], b['totalRequests']) for b in json.load(sys.stdin)['backends']]\""
```

## Bài 1. Chat qua LB

1. Mở web, đăng nhập tài khoản thứ nhất. Mở cửa sổ ẩn danh, đăng nhập tài khoản thứ hai.
2. Nhắn qua lại, gửi một ảnh, rồi bấm F5.

**Đạt khi:** tin hiện ngay không cần tải lại, ảnh mở được, F5 không bị văng ra. Ở cửa sổ C, tổng số WebSocket tăng.
Nếu hai người nằm ở hai backend khác nhau mà vẫn nhận tin của nhau thì Redis đang nối các backend đúng.

Nút Google và GIF chưa có trên bản web này.

## Bài 2. Round Robin

**[Cửa sổ B]** Đổi thuật toán, chờ cấu hình có hiệu lực rồi đếm:

```bash
echo '{ "LoadBalancer": { "Algorithm": "RoundRobin" } }' > lb-runtime/loadbalancer.json; sleep 5; count
```

**Đạt khi:** ba máy xấp xỉ 10/10/10. Có người đang dùng web thì số có thể lệch một chút.

## Bài 3. Least Connections

Giữ **một** tài khoản đăng nhập trên web, đóng các tab còn lại. Cửa sổ C phải có đúng một máy có 1 WebSocket.

**[Cửa sổ B]** Về lại thuật toán mặc định rồi đếm:

```bash
echo '{}' > lb-runtime/loadbalancer.json; sleep 5; count
```

**Đạt khi:** máy đang giữ WebSocket gần như không nhận request, hai máy kia chia nhau khoảng 15/15.

## Bài 4. Chia theo trọng số

**[Cửa sổ B]** chat2 mạnh nhất, chat4 yếu nhất:

```bash
echo '{ "LoadBalancer": { "Algorithm": "WeightedRoundRobin", "Backends": { "chat2": { "Weight": 5 }, "chat3": { "Weight": 3 }, "chat4": { "Weight": 2 } } } }' > lb-runtime/loadbalancer.json; sleep 5; count
```

**Đạt khi:** xấp xỉ 15/9/6. **Xong bài này nhớ trả về mặc định:**

```bash
echo '{}' > lb-runtime/loadbalancer.json
```

## Bài 5. Một backend chết

**[SSH vào chat3]** Tắt API:

```bash
sudo docker stop chatapp-backend
```

**Đạt khi:** sau tối đa khoảng 18 giây, cửa sổ C báo chat3 `Unhealthy`; chạy `count` chỉ còn chat2 và chat4; web vẫn
nhắn tin được. Người đang ở chat3 mất kết nối vài giây rồi tự nối lại.

**[SSH vào chat3]** Bật lại, chat3 phải về `Healthy`:

```bash
sudo docker start chatapp-backend
```

## Bài 6. Một load balancer chết

**[SSH vào cả lb1 và lb2]** Kiểm tra trước. Phải thấy `True` ở cả hai, một máy `Active`, một máy `Standby`:

```bash
curl -s http://127.0.0.1:8089/lb/status | python3 -c "import json,sys; s=json.load(sys.stdin); print(s['node'], s['ready'], s['failover'])"
```

> Chưa thấy đủ `Active` và `Standby` thì đừng tắt máy nào: sẽ không có ai thay và web sập.

**[SSH vào máy Active]** Giết LB:

```bash
sudo docker kill $(sudo docker ps -qf name=loadbalancer)
```

**Đạt khi:** cửa sổ A trống khoảng 15 đến 35 giây rồi hiện tên máy kia. Tab chat đang mở tự kết nối lại.

Lần đo chiều lb1 chết, Azure từ chối lần chuyển đầu tiên (403), LB tự thử lại và thành công. Quyền lúc đó mới cấp vài phút,
nên khả năng cao là Azure chưa áp dụng xong. Chưa đo lại để xác nhận.

**[Cùng máy đó]** Bật lại. Nó làm `Standby`, không giành lại IP:

```bash
cd ~/chatapp-lb && sudo docker compose --env-file .env.lb -f docker-compose.lb.yml up -d --no-build
```

**Nếu quá 60 giây web chưa lên:** chạy lệnh bật lại ở trên. IP chưa chuyển đi thì web lên lại ngay.

## Dọn dẹp

- `lb-runtime/loadbalancer.json` là `{}` trên cả lb1 và lb2.
- chat2, chat3, chat4 đều `Healthy`.
- lb1 và lb2 đều đang chạy, một `Active`, một `Standby`.

## Giới hạn cần nói thật khi báo cáo

- PostgreSQL, Redis và worker chỉ có trên máy `chat`. Máy đó chết thì cả hệ thống dừng.
- LB chết thì web gián đoạn 17,5 đến 30,6 giây (mỗi chiều đo một lần), không phải bằng 0.
- Đây là test chức năng, chưa đo số người dùng tối đa. Auto scaling chưa có.
