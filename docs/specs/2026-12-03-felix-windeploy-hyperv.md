# Nghiệm thu Felix WinDeploy trên Hyper-V

Ngày 03/12/2026, chạy mã trong repo `felix-windeploy` với FelixPE 26.5.7 và ISO Windows 11 24H2. Hai ISO có SHA-256 lần lượt là `183BA535727803D2164E8F353ED70A1F2530E9A504A72D0602251F7909028399` và `E17D9C42E501AA9431F149E0C2F181C810AD5D5C4F849C9E09CB41C09F203721`.

## Gen2 UEFI/GPT, cài từ ISO vào đĩa trắng

VM `WinDeploy-E2E-8c29f63d` cài Windows 11 Pro 24H2 build 26100.9711 vào VHDX đích 64 GiB bằng wimlib. Runner trong FelixPE kết thúc mã 0. Hậu kiểm xác nhận tệp Windows, loader và BCD có đủ. Bước cấu hình Windows Recovery hoàn thành trong PE.

Sau khi gỡ DVD và VHDX payload, VM boot từ VHDX đích đến desktop. Ảnh cuối hiển thị tài khoản `FelixAdmin`. Chưa đo nhóm quyền của tài khoản hoặc chạy `reagentc /info` từ Windows đã boot.

Log và ảnh nằm trong `artifacts/hyperv/WinDeploy-E2E-8c29f63d/`. Đã đối chiếu SHA-256 của 17 tệp từ báo cáo và dọn VM cùng VHDX tạm. Lượt này chạy qua integration runner. Các bước chọn nguồn và xác nhận đích trên giao diện vẫn cần nghiệm thu riêng.

## Gen1 BIOS/MBR, cài từ SWM vào đĩa trắng

VM `WinDeploy-E2E-1c227bd1` chạy FelixPE ở chế độ BIOS. Harness chia ảnh cài Windows thành bốn tệp SWM. Runner cài Windows 11 Pro build 26100.9711 lên VHDX 64 GiB, dựng BCD và cấu hình Recovery. Hậu kiểm trong PE xác nhận tệp Windows, loader và BCD có đủ, runner trả mã 0.

Sau khi tháo DVD và payload, VM boot từ VHDX đích và báo không tìm thấy hệ điều hành. Ca BIOS chưa đạt. Đã lưu ảnh boot và đối chiếu SHA-256 của 18 tệp báo cáo tại `artifacts/hyperv/WinDeploy-E2E-1c227bd1/`. Harness đã dọn fixture của lượt đầu.

### Chẩn đoán BIOS/MBR trên `WinDeploy-E2E-31dcafd0`

Lượt cài lại tái hiện lỗi boot. VHDX đích nằm ở IDE 0:0. MBR có đúng một mục active, trỏ tới phân vùng System ở LBA 2048. SHA-256 của MBR và boot sector NTFS khớp giữa lần đọc trong FelixPE và lần gắn chỉ đọc trên host. Chuỗi báo lỗi trên màn hình xuất hiện trong mã boot sector NTFS.

Đọc các volume trên host cho thấy phân vùng System active thiếu `bootmgr` và thư mục `Boot`. Cả hai nằm trên phân vùng Windows. Khi dựng đích sau khi xoá đĩa, WinDeploy đã coi hai định danh rỗng trước khi tạo phân vùng là cùng một phân vùng, rồi chuyển đích ghi tệp boot sang Windows. Điều kiện dùng chung System giờ chỉ áp dụng cho chế độ cài vào phân vùng có sẵn.

Dựng lại boot files bằng BCDBoot trên phân vùng System của bản sao VHDX đưa VM tới desktop Windows với tài khoản `FelixAdmin`. Bằng chứng nằm trong `artifacts/hyperv/WinDeploy-E2E-31dcafd0/`. Lượt cài sạch từ bản đã sửa được kiểm riêng.

### Cài sạch bằng bản đã sửa trên `WinDeploy-E2E-e92b6ca1`

Ca tích hợp MBR trên VHDX xác nhận đích ghi tệp boot là System active và tách khỏi phân vùng Windows. FelixPE 26.5.7 cài Windows 11 Pro 24H2 từ bộ SWM bốn phần với runner mã 0. Sau khi tháo DVD và payload, VM Gen1 boot từ VHDX tới desktop với tài khoản `FelixAdmin`. Journal ghi System ở offset 1.048.576 và Windows ở offset 577.765.376. Báo cáo nằm trong `artifacts/hyperv/WinDeploy-E2E-e92b6ca1/`.

Bản đọc MBR trong FelixPE ghi phân vùng Recovery ở mục 3 với mã `0x07` trước lần khởi động Windows đầu tiên. Bản đọc VHDX từ host cho cùng kết quả. Script DiskPart đã chạy `set id=27 override` trước khi format NTFS. Lượt đo và bản sửa được ghi ở mục Recovery trên BIOS/MBR bên dưới. Trạng thái WinRE từ `reagentc /info` trên Windows đã boot còn chờ đo.

## GPT cài lại từ WIM trên phân vùng có sẵn

VM `WinDeploy-E2E-803f4e1b` cài lại Windows từ `install.wim` và boot tới màn hình chọn quốc gia của OOBE. Sau khi VM tắt, SHA-256 tệp mẫu và vị trí phân vùng `Data` vẫn khớp.

Ca giữ mục BCD trỏ đến `Data` chưa đạt. BCDEdit trên host đã tạo tham chiếu native VHD ngay lúc chuẩn bị mẫu, và FelixPE hiển thị `unknown` cả trước và sau cài. Runner đã được sửa để gán tham chiếu trong FelixPE và yêu cầu cả `device` lẫn `osdevice` trỏ đến đúng phân vùng `Data`. Cần kiểm lại trên bản sao VHDX mới. Sau khi chụp ảnh Windows boot, harness khởi động lại FelixPE để kiểm SHA-256, vị trí, kích thước, số sê-ri volume và hai trường BCD theo ký tự ổ mà FelixPE vừa gán cho đúng GUID của `Data`. Kết quả của bước này nằm trong `pe-out/preservation-after-boot.json` khi kiểm thành công.

### Kiểm lại trên WinDeploy-E2E-f271bd36

Lượt cài từ WIM vào phân vùng Windows có sẵn kết thúc mã 0. Menu khởi động hiển thị Windows 11 và `Keep entry`. Windows vào màn hình chọn quốc gia của OOBE, rồi VM tắt và khởi động lại FelixPE để kiểm lần cuối.

Ba tệp `preservation-before.json`, `preservation-after.json` và `preservation-after-boot.json` giống nhau theo SHA-256. Tệp mẫu trên `Data` giữ nguyên mã SHA-256, phân vùng giữ nguyên vị trí, kích thước 1 GiB và số sê-ri volume. Mục BCD giữ nguyên GUID. Cả `device` và `osdevice` trỏ tới `E:`, ký tự FelixPE gán cho đúng GUID của phân vùng `Data`. Bộ chạy kiểm thử gọi trình cài trực tiếp. Luồng chọn đích và kiểm dòng `Keep` trên giao diện còn chờ nghiệm thu.

Ảnh, log và danh sách SHA-256 nằm trong `artifacts/hyperv/WinDeploy-E2E-f271bd36/`.

## Gen1 BIOS/MBR, dùng chung Windows và System

Lượt `WinDeploy-E2E-d713f6a2` xác nhận VHDX có một phân vùng NTFS chưa active. WinDeploy qua bước kiểm trước cài, rồi dừng sau khi format với lỗi `BIOSFixture changed after review.` Bước đặt active vẫn đối chiếu số sê-ri volume của phân vùng Windows trước lúc format. Bản sửa nhận diện phân vùng vừa format trên đúng đĩa bằng số phân vùng, vị trí và kích thước, rồi kiểm lại offset bằng DiskPart trước khi đặt active. Build Release đạt.

Báo cáo của lượt tái hiện lỗi nằm trong `artifacts/hyperv/WinDeploy-E2E-d713f6a2/`.

Lượt `WinDeploy-E2E-35a87db2` trên bản sửa cài từ ISO vào đúng phân vùng NTFS có sẵn. Phân vùng số 1 giữ nguyên vị trí và kích thước. Số sê-ri volume đổi sau format và cờ active chuyển từ tắt sang bật. Journal ghi cùng định danh phân vùng cho Windows và System. Runner trả mã 0. VM boot từ VHDX tới desktop với tài khoản `FelixAdmin`. Ảnh, log và SHA-256 nằm trong `artifacts/hyperv/WinDeploy-E2E-35a87db2/`.

## Find Source trong FelixPE

VM Gen2 `WinDeploy-E2E-d7bf409e` mở hộp thoại Find Source với bộ dò nguồn thật. Kết quả có `win11.iso`, `install.wim` và `install.swm`, mỗi nguồn có 10 edition. Hộp thoại bỏ qua `boot.wim` có trên đĩa thử. Nút Use trả về đường dẫn ISO đã chọn. Runner sau đó cài Windows từ ISO và trả mã 0. Windows hiển thị lỗi tự đăng nhập nên lượt này chưa đo được quyền tài khoản và WinRE. Bằng chứng nằm trong `artifacts/hyperv/WinDeploy-E2E-d7bf409e/`.

## WinRE và tài khoản sau boot trên Gen1

VM `WinDeploy-E2E-61dd1b83` cài sạch từ SWM rồi vào desktop. Lệnh trong Windows xác nhận hostname `WS-E2E`, tài khoản `ws-e2e\felixadmin`, nhóm Administrators có trạng thái Enabled và `EditionID=Professional`. `reagentc /info` xác nhận WinRE Enabled và trỏ tới `harddisk0\partition3\Recovery\WindowsRE`. Bằng chứng nằm trong `artifacts/hyperv/WinDeploy-E2E-61dd1b83/`.

## WinRE và tài khoản sau boot trên Gen2

VM `WinDeploy-E2E-f0ca97b6` cài sạch từ ISO và vào desktop. Lệnh trong Windows xác nhận hostname `WS-E2E`, tài khoản `ws-e2e\felixadmin`, nhóm Administrators có trạng thái Enabled và `EditionID=Professional`. `reagentc /info` xác nhận WinRE Enabled tại `harddisk0\partition4\Recovery\WindowsRE`. Bằng chứng nằm trong `artifacts/hyperv/WinDeploy-E2E-f0ca97b6/`.

## Chọn đích GPT và xác nhận trong FelixPE

VM `WinDeploy-E2E-bc7449fa` mở WIM và đọc dữ liệu đĩa thật qua nguồn đích của giao diện. Tệp BCD trên đĩa GPT khiến WinDeploy gắn nhãn `RunningWindows` và chặn chọn đích. Đĩa chứa bộ cài có nhãn `HoldsSetupFiles` như dự kiến. Bản sửa trong FelixPE chỉ xem phân vùng đang khởi động là dấu hiệu của hệ điều hành đang chạy. Ảnh và log tái hiện nằm trong `artifacts/hyperv/WinDeploy-E2E-bc7449fa/`.

Lượt kiểm lại `WinDeploy-E2E-52fbe73d` chọn được đĩa GPT đích và vẫn chặn đĩa chứa bộ cài. Ảnh hộp thoại xác nhận hiển thị đúng phân vùng Windows, EFI và dòng Keep có `E: Data`. Nút Install Windows trả về xác nhận cho bộ kiểm thử. Ca này dừng ở hộp thoại, trước khi gọi trình cài. Ảnh và log nằm trong `artifacts/hyperv/WinDeploy-E2E-52fbe73d/`.

## Cài vào GPT từ cửa sổ chính

VM WinDeploy-E2E-f1ec82bc cài Windows 11 Pro từ WIM sau khi chọn phân vùng và xác nhận trên cửa sổ chính. Journal ghi giai đoạn Completed trên đúng đĩa. Menu boot vẫn hiện Keep entry và Windows vào màn hình chọn quốc gia. FelixPE đọc lại mục BCD sau boot và xác nhận cả device lẫn osdevice vẫn trỏ vào Data. SHA-256 tệp mẫu, vị trí, kích thước và số sê-ri volume khớp trước cài, sau cài và sau boot.

Lượt trước đã phát hiện đường dẫn nhật ký xuất có thể mất khi WinDeploy gỡ ký tự ổ tạm. Cửa sổ chính giờ dùng nhật ký trong phiên FelixPE nếu đường dẫn xuất không còn truy cập được. Ảnh, log và SHA-256 nằm trong artifacts/hyperv/WinDeploy-E2E-f1ec82bc/.

## Mã phân vùng Recovery trên BIOS/MBR

Phép đo trên VHDX 512 MiB cho thấy DiskPart đặt mã 0x27, rồi lệnh format NTFS đổi mã về 0x07. Gán ký tự ổ trước khi đặt mã 0x27 giữ được cả mã phân vùng và đường dẫn tạm để trình cài cấu hình WinRE. Bản sửa áp dụng thứ tự này khi cài sạch, tạo Recovery bằng cách thu nhỏ Windows hoặc chuẩn bị phân vùng Recovery có sẵn trên MBR.

Lượt Hyper-V Gen1 WinDeploy-E2E-a3c64ce1 cài sạch từ SWM và xác nhận phân vùng số 3 có mã 0x27 khi đọc VHDX từ host. Sau khi Windows khởi động, reagentc /info báo Enabled tại harddisk0\partition3\Recovery\WindowsRE. Kiểm thử Core đã xác nhận thứ tự lệnh khi cài sạch và khi thu nhỏ Windows để tạo Recovery. Lượt Hyper-V này kiểm đường cài sạch.

Bằng chứng nằm trong artifacts/hyperv/WinDeploy-E2E-a3c64ce1/.

Hai ca bố cục trên VHDX 40 GiB gắn vào Windows host cũng đạt. Ca thu nhỏ Windows tạo Recovery NTFS 1 GiB có mã 0x27. Ca dùng lại phân vùng Recovery FAT32 chuyển sang NTFS, giữ nguyên vị trí và kích thước, có ký tự ổ và mã 0x27. Hai ca gọi trực tiếp bộ điều phối lưu trữ để kiểm bước chuẩn bị phân vùng. Xem mbr-recovery-paths-host.log trong thư mục bằng chứng của ca Gen1.

Lượt WinDeploy-E2E-c18f7a2b chạy lại hai ca bố cục trong FelixPE 26.5.7 trên Hyper-V Gen1. Cả hai qua với mã 0x27, NTFS và dung lượng 1 GiB. Bộ chạy kiểm tra ký tự ổ của Recovery trong FelixPE trước khi dọn. Thư mục artifacts/hyperv/WinDeploy-E2E-c18f7a2b/ chứa ảnh, log và SHA-256. Hai ca này dừng sau bước chuẩn bị phân vùng. Ca cài sạch ở trên xác nhận WinRE sau boot.

## Cài sạch GPT từ Find Source

VM WinDeploy-E2E-0ca389f2 mở Find Source từ cửa sổ chính trong FelixPE. Hộp thoại tìm được ISO, WIM và SWM, mỗi nguồn có 10 edition, và loại boot.wim. Chọn ISO rồi nhập số đĩa để xác nhận cài sạch UEFI/GPT. Trình cài hoàn tất trên VHDX 64 GiB. Windows 11 Pro khởi động tới desktop với FelixAdmin thuộc nhóm Administrators và WinRE Enabled. Xem artifacts/hyperv/WinDeploy-E2E-0ca389f2/.

Màn hình xác nhận BIOS giờ ghi thao tác đặt active ở dòng System nếu phân vùng đích chưa active. Kiểm thử WPF với đĩa mô phỏng xác nhận nội dung hiển thị cho phân vùng dùng chung Windows/System. Ca Hyper-V 35a87db2 trước đó đã xác nhận thao tác đặt cờ và boot. Lượt WinDeploy-E2E-516dbcf2 xác nhận trên FelixPE 26.5.7, Hyper-V Gen1. Hộp xác nhận hiển thị phân vùng C: BIOSFixture cho Windows và C: BIOSFixture (mark active) cho System. Phân vùng NTFS chưa active khi mở hộp thoại. Lượt kiểm dừng trước khi cài. Ảnh và nhật ký nằm trong artifacts/hyperv/WinDeploy-E2E-516dbcf2/.

## Cài BIOS vào phân vùng dùng chung từ cửa sổ chính

Lượt WinDeploy-E2E-81ed2aac cài từ ISO trên Hyper-V Gen1. Hộp xác nhận ghi Windows và System dùng cùng phân vùng NTFS chưa active, với thao tác mark active ở dòng System. Sau cài, nhật ký ghi Completed và cùng định danh cho Windows và System. VHDX còn đúng một phân vùng MBR, giữ vị trí và kích thước, với cờ active bật. Sau khi tháo DVD và payload, máy ảo khởi động tới desktop FelixAdmin. Ảnh, nhật ký và SHA-256 nằm trong artifacts/hyperv/WinDeploy-E2E-81ed2aac/.
