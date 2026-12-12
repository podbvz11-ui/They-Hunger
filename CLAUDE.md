# They Hunger 작업 지침 (Claude용)

*They Are Billions*의 협동 생존(벽짓살) 모드. [patatties/TABMultiplayer](https://github.com/patatties/TABMultiplayer)의 포크이며,
락스텝 멀티플레이(스팀 P2P, LAN, IP) 위에 벽짓살 규칙을 얹는다. TABModLoader 1.1.9가 모드를 로드한다.
**사용자와는 한국어로 대화한다.**

**이 저장소는 공개 저장소다.** 다음은 절대 커밋하지 않는다:
- 디컴파일한 게임 코드, 게임/엔진 DLL, 세이브 파일 (`.gitignore` 참고);
- 개인 정보 (스팀 ID, 로그나 스크린샷에 나온 친구 이름 등).

## 저장소와 원작

- `origin` = github.com/podbvz11-ui/They-Hunger (우리 저장소, 기본 브랜치 `main`)
- `upstream` = github.com/patatties/TABMultiplayer (원작). 원작의 수정은 `git fetch upstream` 후 병합해서 받는다.
- 병합 충돌을 줄이려고 **네임스페이스, 프로젝트 폴더(`src/TABMultiplayer`), 클래스 이름은 원작 그대로 둔다.**
  바꾼 것은 동작에 영향을 주는 이름뿐이다: DLL `TheyHunger.dll`, 모드 폴더 `Mods\TheyHunger`, ini `TheyHunger.ini`,
  로그 `TheyHunger.log`, 문서 폴더 `Documents\My Games\They Are Billions\TheyHunger`, 모드 Id `theyhunger`,
  Harmony Id `theyhunger.mod`, 스팀 로비 표식 `theyhunger`, LAN 표식 `THGR!`, 자동 업데이트 주소(우리 저장소 릴리스, 자산 `TheyHunger.zip`).
- 원작의 인게임 피드백(원작자 디스코드 웹훅, `Net/Feedback.cs`와 멀티플레이 창의 "의견 보내기")은 통째로 지웠다. 피드백은 받지 않는다(사용자 2026-12-12: 플레이어 의견은 사용자가 따로 확인). 원작을 병합할 때 되살리지 않는다.
- `changelog-decisions.md`와 `docs/`의 대부분은 **원작자의 기록**이다(영어/네덜란드어 원문 인용 포함). 참고 자료로만 쓴다.
  우리 할 일은 [to-do.md](to-do.md), 우리 결정은 to-do.md 아래 "결정 기록"에 적는다.

## 작업 규칙

- 사용자는 일상적인 작업(파일 수정, 빌드, 설치, 명령 실행)을 묻지 않고 진행하길 원한다. 결제, 영구 삭제, 다른 사람에게 메시지를 보내는 일은 확인한다.
- **게임 폴더는 모드 배포(`Mods\TheyHunger`) 외에는 바꾸기 전에 알린다.** 게임 exe 원본 백업: `C:\Mods\_backup\game-1.0.14.29\`.
- 커밋은 작업 단위로. 기본 브랜치에 직접 커밋하지 말고 브랜치를 만든다.
- **릴리스는 친구들에게 자동 업데이트로 바로 배포된다.** 테스트를 통과한 빌드만 `tools/release.ps1`로 릴리스한다.
- 게임 창을 띄우는 테스트(run-tests, ui-check, play-two)는 사용자가 언제 해도 된다고 했다(2026-12-10). 테스트 창은 백그라운드에서 조용히 돈다.
- 메인 메뉴에 모드 버전이 작게 표시된다(`UI/MenuVersion.cs`, "They Hunger build-…" / "They Hunger dev build …").

## 결정론 규칙 (엄격)

모든 PC가 정확히 같은 시뮬레이션을 계산해야 한다. 시뮬레이션에서 도는 코드(로직 틱, 물리, 명령 적용, 프레임 큐, 레벨 로드)는
다음을 지킨다. UI, 로그, 네트워크, 파일 이름은 시뮬레이션 상태를 쓰지 않는 한 자유다.

- **시드 없는/로컬 값 금지**: 시드 없는 `new System.Random()`, `Guid.NewGuid()`, `DateTime.Now/UtcNow`, `Environment.TickCount`,
  `Stopwatch`, 프레임 시간 금지. 게임의 시드 난수(SimRandom이 로직 틱의 `DXRandom`을 대체), `DeterministicClock.Ticks`, `GameTime`을 쓴다.
  시뮬레이션 데이터로 시드를 고정한 `System.Random`은 괜찮다.
- **순서가 정해진 반복만**: `Dictionary`/`HashSet`의 순회 순서가 결과(어느 엔티티 먼저, 어느 대상, 효과 순서)를 정하면 안 된다.
  먼저 안정적인 키(엔티티 ID)로 정렬한다. 합계, 개수, 키별 대입은 순서와 무관해서 괜찮다.
- **스레드**: 시뮬레이션 상태는 로직 틱, 물리 단계, 또는 틱 사이 메인 스레드에서만 쓴다. 병렬 작업은 자기 인덱스 항목만 건드리고,
  공유 상태에 대한 결과는 나중에 목록 순서대로 적용한다. UI, 네트워크, 타이머 스레드에서 시뮬레이션 상태를 읽거나 쓰지 않는다.
- **프레임마다 시뮬레이션 금지**: 그려지는 프레임마다 도는 코드(렌더, 카메라, UI)는 시뮬레이션 상태를 바꾸지 않는다. 프레임 수는 PC마다 다르다.
- **레벨 로드를 넘어 살아남는 상태**(정적 필드)는 게임 시작마다 초기화한다.
- **플레이어 입력은 명령으로**: 버튼 클릭 등은 lockstep 명령(`Determinism/InputCapture.cs`)으로 보내 모든 PC에서 같은 틱에 적용한다.
- 시계, 시뮬레이션, 프레임 순서를 바꾸면 커밋 전에 두 창 테스트(봇, 지연, 느린 창 2, 리싱크)와 `VerifyDeterminism` 리플레이를 돌린다.
- 새 게임 규칙은 원작의 `Extras` 구조(`src/TABMultiplayer.Extras`, `Extras/ExtrasLoader.cs`)처럼 켤 때만 패치되게 만든다.

## 이 PC의 개발 환경 (2026-12-10 구성)

| 항목 | 위치 |
|---|---|
| 게임 (스팀 1.0.14.29 + TABModLoader 1.1.9) | `E:\Steam\steamapps\common\They Are Billions` (환경 변수 `TAB_GAMEDIR`) |
| 모드 로더 zip | `C:\Mods\_downloads\TABModLoader-v1.1.9` (SHA256 `3B4A0860…C12B`) |
| 참조 어셈블리 | `C:\Mods\TAB-refs` (`tools\extract-refs.ps1`) |
| 디컴파일 (연구용, 커밋 금지) | `C:\Mods\TAB-decompiled` (`ilspycmd -p -o <dir> <dll>`) |
| 백업 | `C:\Mods\_backup` |
| .NET SDK 9, Zig 0.17.1 | winget으로 설치. 새 터미널이 아니면 `C:\Program Files\dotnet\dotnet.exe` 전체 경로 사용 |

## 자주 쓰는 명령

```powershell
.\tools\build-physics.ps1                                          # 자체 물리 라이브러리 (native\bin). 없으면 모드에 포함되지 않음
dotnet build src/TABMultiplayer -c Release -p:DeployToGame=true    # 빌드 + Mods\TheyHunger 배포
.\tools\deploy.ps1                                                 # 빌드 + 배포 + Smart App Control 확인
.\tools\run-tests.ps1 -Runs 1 -Parallel 2 -Extra "AutoSession=auto;AutoSessionPlayers=2;AutoSessionSave=newmap:1,0,2;NetMode=off;ReplayInputs=;RecordTicks=900"
.\tools\test-programme.ps1                                         # 릴리스 전 테스트 (~7분)
.\tools\release.ps1                                                # GitHub 릴리스 (podbvz11-ui/They-Hunger)
.\tools\run-editor.ps1 -Commands "layout TheyHunger layout-ref.png","exit"  # 에디터 + 맵 도구 명령 (스팀 확인 창 없이)
```

- 로그: `<게임>\Mods\TheyHunger\TheyHunger.log`, `Documents\My Games\They Are Billions\ZXLog.txt`
- 리플레이 검증: ini에 `PlayReplay=<폴더>`, `FastForwardSpeed=10`, `VerifyDeterminism=true` → 로그 끝에 `REPLAY VERIFIED: 0 DESYNCS`
- 테스트 세부 내용은 원작 문서 [docs/test-programme.md](docs/test-programme.md)를 참고한다.
