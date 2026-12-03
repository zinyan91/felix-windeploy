# Felix WinDeploy VM harness

Chạy `Invoke-WinDeployE2E.ps1` trong PowerShell có quyền Administrator. Harness dùng hai VHDX mới, bỏ card mạng của VM và giữ báo cáo riêng theo từng lượt trong `.tmp/<tên VM>-report`.

```powershell
.\tests\vm\Invoke-WinDeployE2E.ps1 -PeIsoPath <FelixPE.iso> -WindowsIsoPath <Windows.iso>
.\tests\vm\Invoke-WinDeployE2E.ps1 -PeIsoPath <FelixPE.iso> -WindowsIsoPath <Windows.iso> -Generation 1 -SourceKind Swm
```

Mặc định dùng Gen2 UEFI và cài từ ISO. Với `-SourceKind Swm`, DISM tách `sources/install.wim` thành nhiều tệp và ghi SHA-256 từng phần vào manifest. Sau khi FelixPE cài thành công, harness tháo DVD và payload, boot từ VHDX đích rồi chụp ảnh để đối chiếu. Kiểm ảnh boot cùng `pe-out/outcome.json` trước khi ghi nhận kết quả.

Với Gen1, báo cáo ghi thứ tự boot IDE và cờ active từ VHDX đích gắn chỉ đọc. Runner ghi thêm `pe-out/bios-boot-sectors.json` từ lúc còn trong FelixPE, gồm chữ ký MBR, bốn mục phân vùng và thông tin boot sector của phân vùng active. Dùng `-RetainTarget` để giữ VHDX đích trong thư mục báo cáo khi cần chẩn đoán sau boot.

`WinDeployVm.ps1` là khung cho các ca dùng giao diện. `Prepare` chỉ tạo manifest. Các ca chạy giao diện cần có VM và VHDX riêng trước khi gọi `Start`.

## Cài lại trên phân vùng GPT có sẵn

Tạo lượt Gen2 từ ISO với `-RetainTarget` và kiểm ảnh cuối đã vào desktop. Dùng VHDX đích của lượt đó để tạo fixture cài lại. Script tạo bản sao trước khi thu nhỏ phân vùng Windows, tạo `Data`, ghi tệp mẫu và thêm mục BCD `Keep entry`.

```powershell
$seed = '.tmp\WinDeploy-E2E-<id>-report\target.vhdx'
$fixture = .\tests\vm\New-WinDeployExistingFixture.ps1 -SeedVhdx $seed -RunId a1b2c3d4
$params = @{
    PeIsoPath = '<FelixPE.iso>'
    WindowsIsoPath = '<Windows.iso>'
    ExistingTargetVhd = Join-Path $fixture 'target.vhdx'
    ExistingFixtureManifest = Join-Path $fixture 'existing-fixture.json'
}
.\tests\vm\Invoke-WinDeployE2E.ps1 @params
```

Harness trích `install.wim` từ ISO và cài trên bản sao VHDX. Runner kiểm GUID của đĩa và ba phân vùng, so SHA-256 tệp mẫu, vị trí phân vùng `Data` và mục BCD trước và sau khi cài. Báo cáo chứa `preservation-before.json` và `preservation-after.json`. Dùng ảnh boot để xác nhận Windows vào OOBE. Sau đó harness khởi động lại FelixPE và kiểm mục BCD vẫn trỏ vào `Data` theo GUID của phân vùng. Xem `preservation-after-boot.json` và `postboot-stdout.log` trong `pe-out`.

Thêm `-ProbeExistingReview` để chỉ kiểm hộp thoại xác nhận GPT. Thêm `-InstallExistingFromUi` nếu cần chạy ca cài từ cửa sổ chính và thu nhật ký cài cùng bằng chứng giữ `Data` và BCD. Hai tùy chọn dùng chung VHDX và manifest của fixture GPT ở ví dụ trên.

Dùng -Generation 1 -BiosExistingPartition -ProbeBiosReview để kiểm dòng System của hộp xác nhận với phân vùng NTFS chưa active. Bộ chạy lưu bios-review.png cùng log rồi tắt và dọn VM.

Dùng -Generation 1 -BiosExistingPartition -InstallExistingBiosFromUi để chạy trọn ca BIOS. Bộ thử chọn phân vùng NTFS đã tạo trên VHDX, kiểm dòng System báo đặt active, xác nhận từ cửa sổ chính, rồi đối chiếu vị trí và cờ active sau cài. Báo cáo gồm ảnh hộp xác nhận, nhật ký cài và ảnh Windows khởi động từ VHDX đích.
