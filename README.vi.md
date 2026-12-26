# Bộ Công Cụ Di Chuyển Dữ Liệu Salesforce Hỗ Trợ AI & Bulk API 2.0 (`.NET 8` — v2.0.0)

**[English](README.md) | [Tiếng Việt](README.vi.md)**

[![CI](https://github.com/ldo11/enterprise-salesforce-etl-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/ldo11/enterprise-salesforce-etl-dotnet/actions/workflows/ci.yml)
[![CodeQL](https://github.com/ldo11/enterprise-salesforce-etl-dotnet/actions/workflows/codeql.yml/badge.svg)](https://github.com/ldo11/enterprise-salesforce-etl-dotnet/actions/workflows/codeql.yml)

Bộ công cụ di chuyển dữ liệu từ hệ thống cũ (Legacy SQL / ORM) sang **Salesforce Bulk API 2.0 Upsert** viết bằng **C# / .NET 8**, thiết kế theo hướng **đặt cấu hình làm trung tâm (config-first)** và **độc lập với tác tử AI (agent-agnostic)**.

> **Nguyên tắc Quản trị Cốt lõi — AI Đề xuất, Con người Phê duyệt (`AI proposes, human approves`):**
> Tác tử AI (thông qua skill chuẩn hóa tại [`.agents/skills/salesforce-migration/SKILL.md`](.agents/skills/salesforce-migration/SKILL.md)) chỉ đọc bản kê khai cấu trúc **không chứa dữ liệu mẫu và không chứa PII** (`inventory.json`) để đề xuất tệp ánh xạ `mapping.yaml` kèm điểm tin cậy (`confidence`) và lý giải (`rationale`). **Hệ thống khóa cứng việc thực thi bằng mã băm mật mã SHA-256** cho đến khi kỹ sư phụ trách rà soát và chạy lệnh phê duyệt `approve-mapping`.

---

## Kiến Trúc Tổng Quan

```mermaid
flowchart LR
    subgraph SRC["Nguồn Dữ Liệu Cũ (Chỉ Đọc)"]
        PG["PostgreSQL / SQL Server<br/>(Read-Only + Bắt buộc TLS)"]
        DDL["Tệp SQL DDL &amp;<br/>C# ORM / Tên Khóa Cấu Hình"]
    end

    subgraph SCAN["M1: Quét Cấu Trúc Không PII"]
        INV["inventory.json v1.0<br/>(Suy luận FK &lt;0.80, 0 dòng dữ liệu thô)"]
        DOC["db-schema-doc.md<br/>(Sơ đồ Mermaid ER + Danh mục bảng)"]
    end

    subgraph GATE["M2: Ánh Xạ &amp; Cổng Phê Duyệt"]
        SKILL["Skill Pack cho AI Agent<br/>(Đề xuất mapping.yaml)"]
        VAL["MappingValidator + Kahn DAG<br/>(1-Pass &amp; 2-Pass Self-FK)"]
        SHA["MappingApprovalGate<br/>(Khóa chuẩn hóa SHA-256)"]
    end

    subgraph EXEC["M3: Động Cơ Bulk API 2.0 Tổng Quát"]
        PLAN["PreLoadDataQualityChecker<br/>(DQ-01..DQ-10 + Cảnh báo 5 MB Dev)"]
        ORCH["ConfigDrivenSyncOrchestrator<br/>(Chunk UTF-8 LF #N/A &lt;150 MB)"]
        STATE["FileEtlStateStore<br/>(.migration-state/ + sf__Id Manifest)"]
    end

    subgraph TARGET["Salesforce Đích (Cấm Production)"]
        MOCK["MockSalesforceBulkClient<br/>(Mặc định cho CI / Không cần Secret)"]
        SBX["Sandbox / Dev Org trong Allowlist<br/>(--confirm-sandbox + Polly + 401 Refresh)"]
    end

    PG & DDL -->|"scan"| INV -->|"doc"| DOC
    INV & DOC --> SKILL -->|"validate-mapping"| VAL
    VAL -->|"Con người duyệt + approve-mapping"| SHA
    SHA -->|"plan"| PLAN -->|"run"| ORCH
    ORCH <-->|"Không ghi vào DB nguồn"| STATE
    ORCH -->|"--mock"| MOCK
    ORCH -->|"--confirm-sandbox"| SBX
```

---

## 5 Chốt Chặn An Toàn Bắt Buộc

1. **Tách Biệt Tuyệt Đối DB Nguồn Chỉ-Đọc và Kho Trạng Thái ETL**: Kết nối SQL Server luôn ép `ApplicationIntent=ReadOnly` + `Encrypt=Mandatory`; kết nối PostgreSQL ép `default_transaction_read_only=on`. Toàn bộ watermark, hàng đợi lỗi (DLQ), lịch sử chạy và danh sách `sf__Id` được lưu nguyên tử vào `FileEtlStateStore` tại thư mục cục bộ `.migration-state/<migrationId>/` — **tuyệt đối không ghi bất kỳ byte nào vào cơ sở dữ liệu nguồn**.
2. **Cổng Phê Duyệt Mật Mã `SHA-256`**: Lệnh `run` kiểm tra `approval.status == "approved"`, tên người duyệt `approvedBy` và đối chiếu `approval.specSha256` theo thời gian hằng (`FixedTimeEquals`). Mọi chỉnh sửa trên `mapping.yaml` sau khi duyệt đều làm mất hiệu lực chữ ký và chặn thực thi ngay lập tức.
3. **Chặn Cứng Môi Trường Salesforce Production**: `SalesforceHostGuard` từ chối mọi tên miền Production (`login.salesforce.com`, `*.my.salesforce.com` không thuộc hậu tố thử nghiệm) và giao thức `http://` trên cả `DomainUrl` lẫn `instance_url` trả về từ OAuth; yêu cầu cờ `--confirm-sandbox` cùng tên miền `*.sandbox.my.salesforce.com`, `*.develop.my.salesforce.com` hoặc `*.scratch.my.salesforce.com`.
4. **Không Thu Thập PII / Secret & Khử Độc Báo Cáo**: Lệnh `scan` chỉ lấy siêu dữ liệu và thống kê tổng hợp (`COUNT`, `DISTINCT`, `MIN/MAX(LEN)`), không bao giờ đọc giá trị `.env` hay chuỗi mật khẩu trong `appsettings.json`. `PiiRedactor` tự động che email, số điện thoại, SSN, Bearer token trong thông báo lỗi DLQ; `SafeReportCsvWriter` trung hòa công thức độc hại (`=`, `+`, `-`, `@`, `\t`, `\r`) trên tệp CSV xuất cho người dùng mà không làm hỏng dữ liệu tải lên Bulk API 2.0.
5. **Chỉ Cho Phép `upsert` & Chống SQL Injection Bằng Danh Sách Trắng**: Phiên bản v1 khóa cứng thao tác `upsert` (từ chối `delete` / `hardDelete`). Mọi định danh bảng/cột đều được tái tạo từ bảng ký tự chuẩn của `StrictIdentifierValidator` và mọi giá trị lọc/watermark đều truyền qua `DbParameter`.

---

## Hai Ứng Dụng Mẫu Đối Chứng (Chứng Minh Tính Tổng Quát)

| Tiêu chí | Ứng dụng 1: Guidewire PolicyCenter ODS (Bảo hiểm P&C) | Ứng dụng 2: Acme Legacy SaaS Billing CRM |
|---|---|---|
| **Hệ quản trị / DDL** | SQL Server 2022 (`sql/01_init_guidewire_ods.sql`) | PostgreSQL 16 (`examples/acme-billing-crm/schema.sql`) |
| **Tệp cấu hình** | [`examples/guidewire/mapping.yaml`](examples/guidewire/mapping.yaml) | [`examples/acme-billing-crm/mapping.yaml`](examples/acme-billing-crm/mapping.yaml) |
| **Mã C# theo nghiệp vụ** | Giữ tương thích ngược + đối chứng khớp 100% qua YAML | **0 lớp C# entity hay mapper mới** (100% chạy bằng cấu hình) |
| **Đối tượng Salesforce** | `Account`, `Contact`, `Opportunity` | `Account` (**tự tham chiếu 2 pha** `Parent.Legacy_ID__c`), `Contact`, `Opportunity`, `Case` |
| **Số liệu thực nghiệm** | `4.000` bản ghi (`300` Account, `1.192` Contact, `2.496` Opportunity, `12` DLQ, `3.988` manifest ID) | `46` bản ghi (`1` bản ghi xóa mềm được lọc bỏ -> tạo mới `38` bản ghi trên 4 object, cập nhật `7` quan hệ cha-con pha 2, `8` DLQ, `45` manifest ID) |

---

## Hướng Dẫn Chạy Nhanh (Quickstart)

### 1. Biên dịch & Chạy Toàn Bộ Kiểm Thử xUnit (Không Cần Secret Ngoài)
```bash
dotnet build GuidewireSalesforceEtl.sln -c Release
dotnet test GuidewireSalesforceEtl.sln -c Release
```

### 2. Chạy Ứng Dụng Mẫu 2 — Acme Legacy SaaS Billing CRM (PostgreSQL, 100% Cấu Hình)
```bash
./examples/acme-billing-crm/run-migration.sh
```
Kịch bản thực thi tuần tự 6 bước (`scan` -> `doc` -> `validate-mapping` -> `plan` -> `run --mock` -> `reconcile`), bảo toàn trọn vẹn tiếng Việt có dấu (`Công ty Cổ phần Phần mềm Sao Khuê`, `Yêu cầu xuất hóa đơn VAT điện tử quý 4`), cấu trúc tập đoàn đa cấp (`Account.Parent.Legacy_ID__c`), lọc xóa mềm (`is_deleted = false`), xóa trắng trường bằng `#N/A`, và cô lập chính xác `8` dòng dữ liệu lỗi vào DLQ không rò rỉ PII.

### 3. Chạy Ứng Dụng Mẫu 1 — Guidewire PolicyCenter ODS (4.000 Bản Ghi)
```bash
mkdir -p migration-work/guidewire
dotnet run --project src/Etl.Worker -- scan --source-dir . --ddl sql/01_init_guidewire_ods.sql --out migration-work/guidewire/inventory.json
dotnet run --project src/Etl.Worker -- validate-mapping --inventory migration-work/guidewire/inventory.json --mapping examples/guidewire/mapping.yaml --require-approved
dotnet run --project src/Etl.Worker -- plan --inventory migration-work/guidewire/inventory.json --mapping examples/guidewire/mapping.yaml --in-memory-guidewire --out migration-work/guidewire/dq-report.json
dotnet run --project src/Etl.Worker -- run --mapping examples/guidewire/mapping.yaml --mock --in-memory-guidewire
dotnet run --project src/Etl.Worker -- reconcile --run-dir .migration-state/guidewire-pc-ods --out migration-work/guidewire/reconciliation-report.md
```

### 4. Chạy Thử Nghiệm Canary Trên Salesforce Sandbox / Developer Org
1. Tạo các trường External ID `Legacy_ID__c` (`Text(80)`, `External ID`, `Unique Case-Insensitive`) và giá trị picklist theo tệp `salesforce-metadata-plan.md` trên môi trường **Sandbox** hoặc **Developer Edition** (**tuyệt đối không dùng Production**).
2. Cấu hình thông tin xác thực qua `dotnet user-secrets` (không bao giờ lưu secret vào git):
   ```bash
   dotnet user-secrets --project src/Etl.Worker set "Salesforce:DomainUrl" "https://<your-sandbox>.sandbox.my.salesforce.com"
   dotnet user-secrets --project src/Etl.Worker set "Salesforce:ClientId" "<YOUR_CONSUMER_KEY>"
   dotnet user-secrets --project src/Etl.Worker set "Salesforce:ClientSecret" "<YOUR_CONSUMER_SECRET>"
   ```
3. Chạy thử nghiệm canary 100 dòng (`--limit 100` — đặc biệt quan trọng với Developer Edition vốn giới hạn dung lượng dữ liệu chỉ **5 MB** / ~2.500 bản ghi):
   ```bash
   export READONLY_SOURCE_CONN="<chuoi-ket-noi-db-chi-doc>"
   dotnet run --project src/Etl.Worker -- run \
     --mapping migration-work/mapping.yaml \
     --connection-env READONLY_SOURCE_CONN \
     --confirm-sandbox \
     --limit 100
   ```

---

## Giới Hạn Thực Tế & Phạm Vi Phiên Bản v1 (Honest Limitations)

- **AI đề xuất, con người phê duyệt — Không cam kết di chuyển tự động 100% không cần giám sát**: Ý nghĩa nghiệp vụ, đơn vị tiền tệ, quy tắc chuyển trạng thái và phân loại dữ liệu nhạy cảm luôn cần con người thẩm định qua bước `approve-mapping`.
- **Hệ quản trị nguồn hỗ trợ sẵn trong v1**: Quét trực tiếp chế độ chỉ-đọc hỗ trợ **SQL Server** và **PostgreSQL**, cùng chế độ đọc tệp **DDL tĩnh** và **JSON fixture**. MySQL và Oracle là điểm mở rộng qua giao diện `ISchemaIntrospector` và `IGenericSourceReader`.
- **Không nhúng SDK gọi LLM hay khóa API trong runtime**: Công cụ `.NET 8` chạy tất định 100%, chi phí token trong CI bằng `$0`. Tác tử AI bất kỳ tương tác qua [`.agents/skills/salesforce-migration/SKILL.md`](.agents/skills/salesforce-migration/SKILL.md).
- **Chỉ hỗ trợ `upsert` trong v1**: Các thao tác xóa vật lý (`delete`, `hardDelete`) bị chặn nhằm tránh mất dữ liệu không thể hoàn tác trên Salesforce; dữ liệu xóa mềm xử lý qua bộ lọc `filter` hoặc ánh xạ trạng thái.
- **Triển khai Metadata thủ công có kiểm soát**: Các trường tùy chỉnh (`Legacy_ID__c`, `*__c`) được xuất ra bản kế hoạch `salesforce-metadata-plan.md` để đội ngũ quản trị triển khai qua SFDX / Change Set thay vì tự động can thiệp cấu trúc org lúc chạy ETL.
- **Chu trình phụ thuộc phức tạp**: Quan hệ tự tham chiếu trên cùng bảng (`Account.ParentId`) được tự động tách làm 2 pha (`Pass 1` + `Pass 2`), nhưng chu trình vòng qua nhiều bảng (`A -> B -> A`) sẽ bị bộ kiểm tra từ chối để kỹ sư chủ động tách khóa.
- **Kiểm thử tự động trên CI dùng `MockSalesforceBulkClient`**: Toàn bộ 42 kịch bản kiểm thử (`49` lượt chạy xUnit) trên GitHub Actions chạy với bộ mô phỏng Bulk API 2.0 không cần secret; các Flow, Trigger, Validation Rule và Duplicate Rule riêng của từng org cần được kiểm chứng bằng đợt chạy canary `--confirm-sandbox --limit 100` trên Sandbox thực tế.
- **Bản quyền & Sở hữu Trí tuệ Lược đồ Bên thứ ba (`R-17`)**: Giữ kết quả quét của các hệ thống ERP/CRM thương mại trong thư mục `migration-work/` (đã được `.gitignore`) và tuân thủ điều khoản bản quyền trước khi gửi siêu dữ liệu lược đồ cho dịch vụ AI bên ngoài.

---

## Hồ Sơ Chất Lượng, Bảo Mật & Báo Cáo Hoàn Thành

- **Báo cáo Kiểm toán Trước Triển khai (M0)**: [`docs/audit/pre-implementation-audit.md`](docs/audit/pre-implementation-audit.md)
- **Báo cáo Đối chứng Hoàn thành (M0–M5)**: [`docs/audit/fulfillment-report.md`](docs/audit/fulfillment-report.md)
- **Danh mục Yêu cầu (`REQ-001`..`REQ-018`)**: [`quality/requirements.json`](quality/requirements.json) (`100.0%` độ phủ, `0` yêu cầu mồ côi)
- **Danh mục Kiểm thử (`TC-001`..`TC-042`)**: [`quality/test-cases.json`](quality/test-cases.json) (`42` ca kiểm thử / `49` lượt chạy xUnit)
- **Báo cáo Bảo mật & Rà soát Thiết kế**: [`quality/security-report.md`](quality/security-report.md) (`0` lỗ hổng mở, CodeQL `0` cảnh báo) & [`quality/design-review-report.md`](quality/design-review-report.md)
- **Ma trận Truy xuất Nguồn gốc HTML Độc lập**: [`quality/traceability-matrix.html`](quality/traceability-matrix.html)

## Giấy phép

MIT © 2026 [ldo11](LICENSE)
