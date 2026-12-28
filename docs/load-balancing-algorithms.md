# Các thuật toán cân bằng tải

Code: `ChatApp.LoadBalancer/Algorithms/`. Test: `ChatApp.LoadBalancer.Tests/AlgorithmTests.cs`.

## Khái niệm chung

- `n`: số backend đang được phép nhận request. Backend unhealthy, disabled, draining hoặc đang mở mạch đã bị
  loại trước khi thuật toán chạy.
- **Tải của backend:** `Load = số HTTP request đang xử lý + số WebSocket đang mở`.

Ba đại lượng dễ nhầm:

| Đại lượng | Ý nghĩa | Dùng để chọn backend? |
|---|---|---|
| Active HTTP requests | Request chưa trả xong | Có |
| Active WebSockets | Người dùng đang giữ kết nối realtime | Có |
| Kết nối TCP trong pool | Kết nối LB giữ sẵn để tái sử dụng, có thể đang rảnh | Không |

### Tránh race condition

Nếu hai request cùng đọc "chat2 có ít kết nối nhất" rồi mới tăng bộ đếm, cả hai sẽ dồn vào chat2.
`BackendPool.Acquire` gộp hai bước vào một lock:

```text
lock:
    candidates = các backend được phép nhận
    nếu rỗng: trả null (LB trả 503)
    chosen = algorithm.Select(candidates)
    chosen.Load += 1
```

Lock chỉ bao quanh vài phép so sánh trong bộ nhớ, không bao quanh thao tác mạng. Chỉ có một lock và không
gọi ra ngoài khi đang giữ nó, nên không có deadlock. Khi request kết thúc, `BackendLease.Dispose` giảm bộ
đếm; `Interlocked.Exchange` bảo đảm chỉ giảm một lần, nên bộ đếm không âm.

Test `Simultaneous_least_connections_requests_do_not_pile_onto_one_backend` cho 300 request đồng thời vào 3
backend và kiểm tra mỗi backend nhận đúng 100.

## So sánh

| Thuật toán | Thời gian | Bộ nhớ thêm | Xét tải | Xét weight | Phù hợp khi |
|---|---|---|---|---|---|
| Round Robin | O(1) | O(1) | Không | Không | Máy giống nhau, request ngắn đều |
| Weighted Round Robin | O(n) | O(n) | Không | Có | Máy khác cấu hình, request ngắn đều |
| Least Connections (mặc định) | O(n) | O(1) | Có | Không | Request dài ngắn khác nhau, WebSocket |
| Weighted Least Connections | O(n) | O(1) | Có | Có | Như trên, máy khác cấu hình |
| Random | O(1) | O(1) | Không | Không | Đường cơ sở để so sánh |
| Power of Two Choices | O(1) | O(1) | Một phần | Không | Rất nhiều backend, nhiều LB |

Đây là chi phí của riêng bước chọn. Bước lọc backend đủ điều kiện trước đó luôn là O(n); với n = 3 đến 6 thì
không đáng kể.

**Vì sao mặc định là Least Connections?** WebSocket của chat sống hàng giờ. Round Robin chia đều số lượt kết
nối mới, nhưng không biết kết nối nào đã đóng, nên lâu dần số người trên mỗi máy lệch nhau.

## 1. Round Robin

Chia lần lượt: chat2, chat3, chat4, chat2...

```text
index = next mod n
next = index + 1
return candidates[index]
```

`next` không bao giờ vượt quá `n` nên không thể tràn số nguyên. Khi `n` giảm, phép `mod` giữ index hợp lệ.

- Ưu: đơn giản nhất, dễ dự đoán. Nhược: không biết backend nào đang bận.

## 2. Weighted Round Robin (Smooth)

```text
với mỗi backend i:  score[i] += weight[i]
chọn backend có score lớn nhất
score[chọn] -= tổng weight
```

Ví dụ weight A=5, B=3, C=2 (tổng 10), điểm sau khi cộng:

| Lượt | A | B | C | Chọn |
|---|---|---|---|---|
| 1 | 5 | 3 | 2 | A |
| 2 | 0 | 6 | 4 | B |
| 3 | 5 | -1 | 6 | C |
| 4 | 10 | 2 | -2 | A |
| 5 | 5 | 5 | 0 | A |
| 6 | 0 | 8 | 2 | B |
| 7 | 5 | 1 | 4 | A |
| 8 | 0 | 4 | 6 | C |
| 9 | 5 | 7 | -2 | B |
| 10 | 10 | 0 | 0 | A |

Thứ tự: A B C A A B A C B A. Sau 10 lượt điểm trở về 0, tỷ lệ đúng 5:3:2, và các lượt xen kẽ thay vì
AAAAABBBCC.

- Ưu: đúng tỷ lệ tuyệt đối, không dồn cục. Nhược: vẫn không biết tải thực tế.

## 3. Least Connections

```text
best = backend có Load nhỏ nhất
nếu bằng nhau: chọn backend lâu chưa được chọn nhất
```

Ví dụ 150 / 80 / 120 kết nối thì chọn backend 80.

Phân xử khi bằng tải: nếu luôn lấy backend đầu danh sách, lúc rảnh rỗi (mọi backend đều 0) mọi request sẽ vào
một máy. Mỗi lần chọn được đánh số thứ tự tăng dần; số nhỏ nhất thắng.

- Ưu: tự thích nghi với request dài và WebSocket. Nhược: coi mọi kết nối nặng như nhau; cần breaker để tránh
  hiệu ứng "hố đen" khi backend lỗi nhanh.

## 4. Weighted Least Connections

```text
Score = Load / Weight, chọn Score nhỏ nhất
```

Chia số nguyên sẽ sai: 4/3 và 3/2 đều thành 1. Code nhân chéo để so sánh chính xác, không cần số thực:

```text
a.Load / a.Weight < b.Load / b.Weight   tương đương   a.Load * b.Weight < b.Load * a.Weight
```

100 kết nối giữ mở với weight 5/3/2 cho đúng 50/30/20.

Lưu ý: khi mọi backend đều rảnh, mọi score bằng 0 nên request lẻ tẻ được chia đều. Weight chỉ có tác dụng
khi có tải đồng thời.

## 5. Random

`return candidates[Random.Shared.Next(n)]`

`Random.Shared` an toàn đa luồng. Tỷ lệ chỉ xấp xỉ đều khi số request lớn.

- Ưu: không cần trạng thái. Nhược: trong ngắn hạn có thể lệch nhiều.

## 6. Power of Two Choices

```text
nếu n = 1: trả về backend đó
bốc ngẫu nhiên hai backend KHÁC nhau
trả về backend có Load nhỏ hơn
```

Để không bốc trùng: bốc lần hai trong `n - 1` vị trí, nếu kết quả lớn hơn hoặc bằng vị trí đầu thì cộng 1.

Về lý thuyết, khi ném n quả bóng vào n thùng, chọn ngẫu nhiên cho tải lớn nhất khoảng `ln n / ln ln n`, còn
chọn tốt hơn trong hai chỉ còn khoảng `ln ln n / ln 2`: chỉ thêm một lựa chọn đã giảm mạnh.

- Ưu: không phải xét mọi backend; khi có nhiều LB, chúng không cùng đổ dồn vào một máy.
- Nhược: với 3 backend, Least Connections chính xác hơn. Backend tải cao nhất không bao giờ được chọn, trừ
  khi bằng tải.

## Sticky session ảnh hưởng thế nào?

Với `/hubs/*`, thuật toán chỉ chạy khi client chưa có cookie hợp lệ hoặc backend cũ không dùng được. Các
request sau đi thẳng tới backend trong cookie, nên phân phối realtime phụ thuộc vào số phiên, không phải số
request.
