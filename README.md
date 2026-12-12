# They Hunger

**벽을 짓고, 함께 살아남다.** *They Are Billions*를 위한 협동 생존 모드(벽짓살)입니다.
스타크래프트 유즈맵 "데이헝거"식 생존 방식을 데이 아 빌리언즈로 옮기는 것을 목표로 합니다.

> **비공식 팬 모드입니다.** Numantian Games와 관계가 없으며 지원을 받지 않습니다.
> "They Are Billions"는 Numantian Games의 상표입니다. 모드에는 게임 파일이 포함되어 있지 않으며,
> 플레이하려면 모든 플레이어가 스팀판 게임을 갖고 있어야 합니다.

## 상태

**개발 중입니다 (친구들과 시험 플레이 단계).** 메인 메뉴의 "THEY HUNGER"로 혼자 또는 친구와 시작합니다.

지금 되는 것:
- 512 × 512 고정 맵: 바위산으로 둘러싸인 명당 42개, 가운데 좀비 기지
- 시작 유닛 1기로 원하는 명당을 골라 본부 건설 (먼저 세운 사람이 차지)
- 플레이어마다 독립 기지와 독립 경제, 모든 건물을 제한 없이 레벨업
- 가운데 좀비 기지에서 날이 갈수록 강해지는 웨이브, 살아 있는 본부마다 나눠 공격
- 스팀 초대, LAN, IP로 최대 8인 협동. 혼자 하는 게임도 저장·불러오기 가능

목표: 벽 강화, 최종 보스

## 설치 (플레이어용)

필요한 것: 스팀판 They Are Billions (1.0.14.29, 스팀 최신 버전).

1. 게임을 끕니다.
2. 시작 메뉴에서 **PowerShell**을 열고 아래 한 줄을 붙여 넣은 뒤 Enter를 누릅니다(관리자 권한은 보통 필요 없습니다).
   ```powershell
   irm https://raw.githubusercontent.com/podbvz11-ui/They-Hunger/main/install.ps1 | iex
   ```
3. 스팀으로 게임을 켜면 메인 메뉴 구석에 "They Hunger 빌드 …"가 보이고, **THEY HUNGER** 메뉴가 생깁니다.

설치 스크립트가 하는 일: 스팀 라이브러리에서 게임 폴더를 찾고, 모드 로더 [TABModLoader 1.1.9](https://codeberg.org/JKstring/TABModLoader)를
내려받아 해시를 확인한 뒤 원래 게임 실행 파일을 `TheyAreBillions.original.exe`로 보관하고 로더로 바꿉니다.
그다음 최신 모드를 `Mods\TheyHunger`에 설치합니다. 이후에는 게임을 켤 때마다 모드가 스스로 업데이트됩니다.

- 게임이 다른 곳에 있어 찾지 못하면: 스크립트를 내려받아
  `powershell -ExecutionPolicy Bypass -File install.ps1 -GameDir "D:\게임 폴더\They Are Billions"`
- 제거(원래 실행 파일 복원, 모드 삭제):
  ```powershell
  & ([scriptblock]::Create((irm https://raw.githubusercontent.com/podbvz11-ui/They-Hunger/main/install.ps1))) -Uninstall
  ```
- 함께 플레이하는 사람은 모두 같은 빌드여야 합니다. 자동 업데이트가 맞춰 주지만, 다르면 로비에 들어갈 수 없습니다.

## 맵 출처

명당(벽으로 둘러싼 방)과 통로로 이루어진 맵 구조와 생존 방식은 스타크래프트 유즈맵 **"데이헝거"**에서 가져왔습니다.
맵 자체는 이 저장소의 에디터 도구(`src/TheyHunger.EditorTools`, `cells` 명령)로 새로 만들었습니다.

## 기반

이 모드는 [patatties/TABMultiplayer](https://github.com/patatties/TABMultiplayer)(MIT)를 포크해 만듭니다.
락스텝 멀티플레이, 스팀 로비와 초대, 결정론적 시뮬레이션, 독립 기지(Co-op) 같은 기반 기능은 모두 원작의 것입니다.
모드 로딩은 JKstring의 [TABModLoader](https://codeberg.org/JKstring/TABModLoader)가 담당합니다.
물리 라이브러리는 [Chipmunk2D](https://chipmunk-physics.net/)와 musl의 수학 함수를 사용합니다
([THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)).

## 빌드 (개발자용)

필요한 것: Windows, [.NET SDK](https://dotnet.microsoft.com/download) 8 이상, [Zig](https://ziglang.org/)(물리 라이브러리),
스팀판 They Are Billions 1.0.14.29와 TABModLoader 1.1.9.

```powershell
# 1회: 모드 로더 exe에서 참조 어셈블리 추출 (C:\Mods\TAB-refs, 저장소 밖)
.\tools\extract-refs.ps1 -LoaderExe "<...>\TheyAreBillions_ModLoaderUpdate.exe"
# 1회: 자체 물리 라이브러리 빌드 (native\bin, git에 올라가지 않음)
.\tools\build-physics.ps1
# 빌드 (+ 게임 폴더의 Mods\TheyHunger에 배포)
dotnet build src/TABMultiplayer -c Release -p:DeployToGame=true
```

게임 폴더는 사용자 환경 변수 `TAB_GAMEDIR`로 지정합니다. 자세한 개발 규칙은 [CLAUDE.md](CLAUDE.md)를 보세요.

**이 저장소는 공개 저장소입니다.** 게임 파일, 디컴파일한 코드, 세이브 파일은 절대 커밋하지 않습니다.

## 라이선스

MIT. [LICENSE](LICENSE)를 보세요. 원작 TABMultiplayer의 저작권 표시를 유지합니다.
