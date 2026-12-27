# Custom Layer 7 Load Balancer

Load balancer và reverse proxy tự viết bằng C# .NET 10 cho ChatApp. Không dùng YARP, Nginx, HAProxy hay
thư viện cân bằng tải nào; chỉ dùng API nền tảng của .NET (Kestrel, SocketsHttpHandler, WebSocket).

Tài liệu liên quan: [thuật toán](load-balancing-algorithms.md), [triển khai và demo](deployment-load-balancer.md).

**Trạng thái:** đang chạy trên lb1 và lb2 với HTTPS. Tự chuyển IP đã đo thật cả hai chiều (gián đoạn 17,5 và
30,6 giây). Dashboard và auto scaling chưa có. Cách thử: [kịch bản test](kich-ban-test.md).

## Kiến trúc

```mermaid
flowchart TD
    C[Trình duyệt] --> LB
    subgraph LB[lb1 hoặc lb2 - ChatApp.LoadBalancer]
        R[Định tuyến] --> S[File tĩnh React]
        R --> H[HttpProxy]
        R --> W[WebSocketProxy]
        H --> P[BackendPool: thuật toán + bộ đếm]
        W --> P
        HC[HealthChecker] --> P
    end
    LB -->|SSH tunnel 9001| A2[chat2 API]
    LB -->|SSH tunnel 9002| A3[chat3 API]
    LB -->|SSH tunnel 9003| A4[chat4 API]
    A2 & A3 & A4 -->|SSH tunnel| D[(PostgreSQL + Redis trên chat)]
    WK[Worker trên chat] --> D
```

| Đường dẫn | Xử lý |
|---|---|
| `/api/*` | Proxy HTTP, cân bằng tự do |
| `/hubs/*` | Proxy HTTP hoặc WebSocket, có sticky session |
| `/lb/health/live` | Process còn sống |
| `/lb/health/ready` | 200 khi còn ít nhất một backend dùng được, ngược lại 503 |
| `/lb/status` | JSON trạng thái, chỉ có trên cổng quản trị loopback 8089 |
| Còn lại | React build, có SPA fallback |

| Thành phần | Trách nhiệm |
|---|---|
| `Backends/BackendPool.cs` | Nơi duy nhất quyết định backend nào được nhận request |
| `Backends/BackendLease.cs` | Giữ chỗ, bảo đảm bộ đếm giảm đúng một lần |
| `Backends/HealthChecker.cs`, `CircuitBreaker.cs` | Phát hiện lỗi chủ động và bị động |
| `Proxy/HttpProxy.cs`, `WebSocketProxy.cs` | Chuyển tiếp dữ liệu |
| `Proxy/SessionAffinity.cs` | Cookie sticky có chữ ký |
| `Proxy/ProxyHeaders.cs` | Quy tắc header |
| `Configuration/SettingsStore.cs` | Kiểm tra và nạp lại cấu hình khi đang chạy |

## Luồng HTTP

```mermaid
sequenceDiagram
    participant C as Client
    participant L as HttpProxy
    participant P as BackendPool
    participant B as Backend
    C->>L: Request
    L->>L: Kiểm tra giới hạn body (413 nếu vượt)
    L->>P: Acquire()
    Note over P: lock ngắn: lọc backend, chọn, tăng bộ đếm
    P-->>L: Lease (hoặc null thì trả 503)
    L->>B: Gửi header + stream body
    alt Có response
        B-->>L: Header
        L-->>C: Header, rồi stream body từng khối 16 KB
    else GET/HEAD/OPTIONS lỗi kết nối
        L->>P: Báo lỗi, Acquire backend khác
        L->>B: Thử lại đúng 1 lần
    else Thao tác ghi, hoặc hết lượt thử
        L-->>C: 502 (mất kết nối) hoặc 504 (timeout)
    end
    L->>P: Dispose lease, giảm bộ đếm
```

## Luồng SignalR và WebSocket

```mermaid
sequenceDiagram
    participant C as Trình duyệt
    participant L as Load Balancer
    participant B as chat3
    C->>L: POST /hubs/chat/negotiate
    L->>B: Thuật toán chọn chat3
    B-->>L: connectionToken
    L-->>C: connectionToken + cookie CHAT_LB_AFFINITY(chat3)
    C->>L: WebSocket /hubs/chat?id=... + cookie
    L->>L: Xác minh chữ ký cookie
    L->>B: Mở WebSocket tới chat3
    B-->>L: 101
    L-->>C: 101
    par client tới backend
        C->>B: frame
    and backend tới client
        B->>C: frame
    end
    B--xL: chat3 sập
    L-->>C: Close 1001
    C->>L: Negotiate lại, sang backend khỏe
```

Tin nhắn giữa hai người ở hai backend đi qua Redis backplane có sẵn của ChatApp, không đi qua LB.
Media WebRTC cũng không đi qua LB; LB chỉ chuyển signaling.

## Health check và failover

```mermaid
stateDiagram-v2
    [*] --> Unknown
    Unknown --> Healthy: lần đầu đạt
    Unknown --> Unhealthy: lần đầu lỗi
    Healthy --> Unhealthy: 3 lỗi liên tiếp
    Unhealthy --> Recovering: 1 lần đạt
    Recovering --> Unhealthy: lỗi
    Recovering --> Healthy: 2 lần đạt liên tiếp
```

```mermaid
sequenceDiagram
    participant H as HealthChecker
    participant P as BackendPool
    participant B as chat3
    loop mỗi 5 giây, song song mọi backend
        H->>B: GET /health/ready (timeout 3 giây)
    end
    B--xB: sập
    Note over P: Request thật lỗi 5 lần liên tiếp thì mở mạch, thường nhanh hơn health check
    H->>B: 3 lần lỗi
    H->>P: Healthy thành Unhealthy
    B->>B: khởi động lại
    H->>P: đạt 2 lần, Healthy và đóng mạch
```

Một backend nhận được request khi: `Enabled` VÀ không `Draining` VÀ `Healthy` VÀ circuit breaker cho qua.
Bốn điều kiện nằm trong một hàm (`CanAccept`), dưới cùng một lock, nên không có hai nguồn trạng thái mâu
thuẫn.

## Tự chuyển giữa lb1 và lb2

Hai LB cùng chạy, nhưng IP public dùng chung chỉ gắn vào một máy. Code nằm trong `Failover/`.

1. Mỗi máy hỏi `http://<ip-chung>/lb/health/ready` 3 giây một lần, đúng đường người dùng đi.
2. Sau 4 lần lỗi liên tiếp, máy dự phòng đọc từ Azure xem ai đang giữ IP.
3. Nếu bản thân nó phục vụ được, nó gỡ IP khỏi máy kia rồi gắn vào mình.

- **Không có hai máy cùng giữ IP:** Azure chỉ cho IP gắn vào một nơi, và mỗi lần ghi đều kèm ETag.
- **Không giành qua giành lại:** máy cũ sống lại thì làm dự phòng. Nếu chưa từng thấy máy giữ IP hoạt động
  (ví dụ tường lửa chưa mở), phải chờ lâu gấp 10 lần mới được chuyển.
- **Database chết thì không chuyển:** cả hai máy đều không sẵn sàng nên chuyển cũng vô ích.
- **Đứt giữa chừng:** IP đã gỡ mà chưa gắn thì vòng kiểm tra sau làm tiếp.
- **Không có mật khẩu Azure trên máy:** dùng managed identity của VM.

WebSocket đang mở sẽ đứt khi chuyển; SignalR tự kết nối lại qua máy mới.

## Quyết định thiết kế

**Vì sao không bao giờ retry POST?** Khi API trên chat2 chết nhưng SSH tunnel còn sống, LB vẫn kết nối được
tới 127.0.0.1:9001 rồi mới bị ngắt. LB không phân biệt được "backend chưa nhận" với "backend đã xử lý xong
rồi chết". Gửi lại có thể tạo dữ liệu trùng.

**Request rỗng cũng phải cẩn thận.** `SocketsHttpHandler` tự gửi lại request không có body khi kết nối đứt.
LB gắn một body rỗng vào thao tác ghi để tắt hành vi đó. Test
`Writes_are_never_sent_twice_when_the_connection_drops` bảo vệ điểm này.

**Vì sao 500 và 503 không mở circuit breaker?** Chúng thường là lỗi ứng dụng hoặc lỗi PostgreSQL/Redis dùng
chung. Nếu tính, một sự cố Redis sẽ loại cả ba backend cùng lúc.

**Vì sao cần breaker khi đã có health check?** Backend chết trả lỗi rất nhanh nên luôn có ít kết nối nhất, và
Least Connections sẽ dồn traffic vào nó ("hố đen"). Breaker chặn sau 5 lỗi, không phải chờ tới 15 giây.

**X-Forwarded-For bị ghi đè, không nối thêm.** Backend dùng IP này để rate limit và chỉ tin một chặng. Nếu
nối thêm giá trị của client, kẻ tấn công có thể giả IP.

**Cookie sticky không có trạng thái phía server.** Nội dung gồm id backend, hạn dùng và HMAC-SHA256. lb1 và
lb2 dùng chung khóa nên xác minh được cookie của nhau. Client không sửa được id backend.

**Timeout theo khoảng im lặng, không theo tổng thời gian.** Upload lớn, SSE và long polling không bị cắt
giữa chừng, còn backend treo vẫn bị phát hiện.

**Bộ nhớ có giới hạn.** Buffer 16 KB mỗi chiều HTTP, 4 KB mỗi chiều WebSocket; không có hàng đợi. Chỉ đọc
khối tiếp theo khi khối trước đã ghi xong (backpressure).

**Không ghi token vào log.** SignalR đặt JWT ở query `access_token`. LB chỉ log đường dẫn và tắt log request
mặc định của ASP.NET Core.

## Đã kiểm chứng (local, 27/12/2026)

- Test tự động: thuật toán, HTTP, WebSocket, SignalR trên cả ba transport, sticky, reload, graceful shutdown.
- Hai API ChatApp thật + worker + Redis + PostgreSQL: hai người dùng ở hai backend nhận tin của nhau.
- Trình duyệt Chrome thật qua LB với 3 backend: test `realtime-live` có sẵn của dự án đạt.
- Kill một trong ba backend trong 40 giây có traffic: 8.555 request, 1 lỗi (một POST trả 502).
- Container: đổi thuật toán và weight khi đang chạy, đúng tỷ lệ 5/3/2, dùng khoảng 27 MB RAM khi gần như rảnh.

Đây là kiểm tra chức năng, không phải benchmark. Chưa có số liệu về số người dùng tối đa.

## Giới hạn hiện tại

- **Chưa phải High Availability toàn phần.** PostgreSQL, Redis và Worker đều nằm trên một VM `chat`. Máy đó
  sập thì cả hệ thống ngừng, dù có bao nhiêu LB.
- Chuyển giữa lb1 và lb2 cần Azure API hoạt động, và web gián đoạn 17,5 đến 30,6 giây (mỗi chiều đo một lần).
- Chứng chỉ TLS phải chép tay sang máy kia sau mỗi lần gia hạn.
- HTTPS tại LB chỉ dùng HTTP/1.1; HTTP/2 chưa bật.
- Backend và database khác region: độ trễ mỗi truy vấn và phí truyền dữ liệu liên vùng.
- Mọi kết nối tới một backend đi chung một phiên SSH, tức một kết nối TCP: mất gói làm chậm tất cả.
- VM B-series có giới hạn CPU credit; kết quả đo ngắn có thể đẹp hơn thực tế kéo dài.
- Backend vừa phục hồi có 0 kết nối nên Least Connections sẽ ưu tiên nó mạnh; chưa có slow start.
- GET không body có thể được `SocketsHttpHandler` tự thử lại trên cùng backend trước khi LB đổi backend.
- Trạng thái và thống kê nằm trong RAM của từng LB, mất khi khởi động lại.
- Người dùng chặn cookie sẽ không có sticky session.

## Hướng phát triển

Phase 2: metrics, dashboard, benchmark. Phase 3 còn lại: đưa HTTPS và IP dùng chung lên VM.
Phase 4: service discovery và auto scaling.
