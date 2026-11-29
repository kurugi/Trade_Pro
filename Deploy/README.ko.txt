TradePro Windows x64 배포본

1. ZIP 전체를 로컬 폴더에 압축 해제합니다.
2. 압축을 푼 TradePro 폴더에서 TradePro.exe를 실행합니다.
3. 첫 실행에서 동봉된 trade_db의 스키마와 거래 데이터를 자동으로 복원합니다.

.NET 런타임과 PostgreSQL 엔진이 포함되어 있습니다. 첫 실행에는 DB를 준비하는 시간이 걸릴 수 있습니다.

운영 데이터는 현재 Windows 계정의 %LOCALAPPDATA%\TradePro\LocalDatabase\data에 저장됩니다. 이후 실행이나 배포 폴더를 교체할 때는 이 DB를 이어서 사용합니다. 프로그램이 닫히면 내장 DB도 종료됩니다.

다른 PC에 최근 데이터를 옮기려면 기존 PC의 앱에서 백업을 저장하고, 새 PC의 앱에서 그 파일을 복원합니다. 이 배포 ZIP에는 기존 전표와 거래처 데이터가 들어 있으므로 해당 데이터를 볼 권한이 있는 사람에게만 전달하세요.

DB 시작 오류가 발생하면 %LOCALAPPDATA%\TradePro\LocalDatabase\postgresql.log를 확인하세요.
