# They Hunger

**벽을 짓고, 함께 살아남다.** *They Are Billions*를 위한 협동 생존 모드(벽짓살)입니다.
스타크래프트 유즈맵 "데이헝거"식 생존 방식을 데이 아 빌리언즈로 옮기는 것을 목표로 합니다.

> **비공식 팬 모드입니다.** Numantian Games와 관계가 없으며 지원을 받지 않습니다.
> "They Are Billions"는 Numantian Games의 상표입니다. 모드에는 게임 파일이 포함되어 있지 않으며,
> 플레이하려면 모든 플레이어가 스팀판 게임을 갖고 있어야 합니다.

## 상태

**초기 개발 중입니다. 아직 플레이할 수 있는 벽짓살 모드는 없습니다.**
현재는 기반이 되는 멀티플레이 모드를 They Hunger 이름으로 옮겨 놓은 단계입니다.

목표:
- 플레이어마다 독립 기지, 512 × 512 맵
- 스팀 초대로 친구와 협동 (최종 목표 8인)
- 시간에 따라 강해지는 좀비 웨이브, 벽 강화, 최종 보스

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
