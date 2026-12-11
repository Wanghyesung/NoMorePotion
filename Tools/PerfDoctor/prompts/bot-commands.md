# 성능 진단 봇 명령 (StudioPerfBot)

봇은 개발 빌드를 켜고 **오프라인으로 MainScene 에 들어간 뒤** 시나리오의 단계를 차례로 실제 플레이한다. 조작은 가상 키보드 · 마우스로 넣어 게임은 사람이 누른 것과 똑같이 받는다. 단계마다 성공 · 실패와 이유를 기록하고, `Label` 이 있는 단계에서 구간이 나뉜다 (보고서에 구간별 프레임 · GC 숫자).

## 시나리오 JSON

```json
{
  "Title": "포션 던지기 · 숲 보스 · 사망",
  "Steps": [
    { "Do": "enterGame" },
    { "Do": "grant", "Potion": "10001", "Count": 8 },
    { "Do": "throw", "Label": "포션 던지기", "Count": 5, "Target": "forward" },
    { "Do": "fightBoss", "Label": "숲 보스전", "Target": "boss:forest", "Seconds": 60, "Potion": "10001" },
    { "Do": "die", "Label": "사망 · 부활" },
    { "Do": "respawn" },
    { "Do": "wait", "Seconds": 3 }
  ]
}
```

필드는 모두 선택이다 (`Do` 만 꼭). 쓰지 않는 필드는 빼도 된다.

**플레이 시간**: 스크립트가 시나리오에 `"Minutes": N` 을 넣는다. 봇은 `enterGame` 뒤부터 시간을 재고, 단계를 다 했는데 시간이 남으면 `enterGame` 다음 단계부터 **되풀이**한다(바퀴). 시간이 다 되면 `wait` · `move` · `goTo` · `fightBoss` 는 남은 시간만큼으로 줄이고, 3초도 안 남으면 거기서 끝낸다.
`Do · Label · Target · Potion · Key · Count · Seconds · Distance · Interval · Teleport`

## 명령

| Do | 하는 일 | 쓰는 필드 |
|---|---|---|
| `enterGame` | 타이틀 → 오프라인 시작 → MainScene · 내 플레이어 준비까지 기다림. 첫 단계가 아니면 봇이 맨 앞에 넣는다 | — |
| `wait` | 가만히 기다림 | `Seconds` (기본 1) |
| `mark` | 구간만 나눔 | `Label` |
| `grant` | 개인 인벤토리에 포션 지급 (개발용 지급 경로) | `Potion` (ID 숫자 또는 이름 일부), `Count` |
| `take` | F 로 포션을 손에 꺼냄 | — |
| `throw` | 우클릭 조준 → 목표를 겨눔 → 좌클릭 던지기를 `Count` 번. 손이 비면 F · Q 로 꺼낸다 | `Target` (기본 forward), `Count`, `Interval` (기본 0.6초) |
| `drink` | 좌클릭 길게 눌러 마시기 | `Count` |
| `shake` | R (포션 흔들기) | `Seconds` (뒤에 기다릴 시간, 기본 3) |
| `goTo` | NavMesh 경로로 **걸어서** 목표까지 (막히면 점프 · 경로 재계산, 시간 안에 못 가면 순간이동하고 기록) | `Target`, `Distance` (멈출 거리, 기본 3), `Seconds` (제한, 기본 90), `Teleport: true` 면 바로 순간이동 |
| `aim` | 목표 쪽을 봄 | `Target` |
| `fightBoss` | 보스 근처(`Distance`, 기본 14m)까지 걸어간 뒤 보스를 겨눠 포션을 계속 던짐. 보스가 죽거나, 내가 쓰러지거나, `Seconds` 가 지나면 끝. 포션이 떨어지면 `Potion` 을 5개씩 (최대 10번) 다시 지급 | `Target` (기본 boss), `Seconds` (기본 60), `Potion`, `Distance`, `Interval` |
| `die` | 내 플레이어에게 큰 피해를 줘 사망 | — |
| `respawn` | 부활 버튼이 열릴 때까지 기다렸다가 부활 | `Seconds` (제한, 기본 60) |
| `key` | 키 하나를 누름 | `Key` (Input System 이름: e · space · leftShift · tab · digit1 …), `Seconds` (누르는 시간) |
| `move` | WASD 를 누르고 있음 | `Key` ("w", "wa", "s" …), `Seconds` |
| `snapshot` | 위치 · HP · 손 상태를 기록에 남김 | — |

## 목표 (`Target`)

- `forward` — 내 앞 10m
- `boss` — 가장 가까운 살아 있는 지역 보스 · `boss:<지역 또는 이름>` — 지역: plain/평원 · forest/숲 · desert/사막 · glacier/빙하 · volcano/화산, 또는 프리팹 · 몬스터 이름 일부
- `monster` — 가장 가까운 일반 몬스터 · `monster:<이름 일부>`
- `crystal` — 마을 수정구슬
- `village` — 부활 지점(마을)
- `pos:x,y,z` — 좌표
- `name:<GameObject 이름>` — 씬의 오브젝트

## 알아 둘 것

- 포션 ID · 이름, 보스 · 몬스터 이름 · 지역 · 좌표는 `Logs/PerfDoctor/scenario/catalog.json` 에 있다 (봇이 게임에 들어갈 때마다 다시 쓴다). 첫 실행이라 없으면 `Assets/**/Resources/ScriptableObjects/Potions` 의 PotionData 나 코드를 보고 정한다. 모르면 `Potion` 을 비워 두면 첫 번째 포션을 쓴다.
- 포션은 시작할 때 없을 수 있다 — 던지거나 마시기 전에 `grant` 로 충분히 준다.
- 보스는 멀리 있을 수 있다 — 걸어가는 시간도 측정에 들어간다 (이동 중 성능도 볼 수 있다). 이동이 목적이 아니면 `goTo` 에 `"Teleport": true`.
- `die` 뒤에는 `respawn` 을 넣어야 다음 단계를 할 수 있다. 혼자일 때 사망으로 판이 끝나면 respawn 이 실패로 기록된다.
- 단계마다 `Label` 을 붙이면 보고서가 그 이름의 구간으로 나뉜다. 같은 행동 묶음에는 같은 이름을 쓴다.
- 한 바퀴는 1~3분 정도로 쓴다 — 시간은 바퀴를 되풀이해 채운다.
- 봇이 도는 동안 사람의 진짜 키보드 · 마우스 · 패드는 게임에 들어가지 않는다 (봇 입력만).
