# SimplePlanes 2 — JWing

Копия кода и зависимостей из установленной SimplePlanes 2 для изучения JWing и его аэродинамики. Файлы из игры не изменялись.

## Сборка аэродинамического ядра

```powershell
dotnet build SP2JWing\SP2JWing.Physics.csproj -c Release
```

Результат — `bin/Release/netstandard2.1/SP2JWing.Physics.dll`. Для сборки по умолчанию используются файлы Unity и `MathNet.Numerics.dll` из установленной SimplePlanes 2 в стандартной папке Steam; другой каталог `Managed` можно задать через `-p:GameManagedPath=...`. `Game.dll` в проект не подключается и собранной библиотеке не требуется.

`Physics/` — собираемая копия аэродинамического ядра: сечения, атмосфера, поляра, расчёт сил и моментов, управляющие поверхности и lifting-line solver. Исходные методы расчёта сохранены; отличия ограничены отделением входов от систем SP2:

- `WingPhysicsInputs` передаёт массивы вместо игрового `WingPhysicsManager`.
- `WingHumidityData` принимает от вызывающего кода массивы высоты, давления, температуры и точки росы вместо чтения ресурса SP2. Массивы принадлежат вызывающему коду и должны оставаться доступными до завершения заданий. Высоты должны быть отсортированы по возрастанию.
- `IAirfoil` содержит только данные профиля, которые нужны аэродинамическому расчёту; методы генерации мешей исключены.
- `ControlSurfaceRuntimeWrapper.Create` принимает подготовленную функцию управления вместо игрового `ControlSurfaceBaseScript`.
- `WingPhysicsPipeline` — новый адаптер для передачи данных и запуска оригинальных заданий по порядку. Вызывающий код явно передаёт solver или `null`, управляет временем жизни массивов и завершением `JobHandle`.

## Четырёхзначные профили NACA

`Naca4Profile` принимает любые четыре цифры профиля с ненулевой толщиной, например `2412` или `NACA 2412`. Геометрия сечения, таблица параметров и расчёт поляры перенесены из `NACAFoils.NACA4Digit` SP2; остальные используемые таблицы находятся в `StandardPhysicsFunctions`.

```csharp
using Assets.Scripts.Craft.Wings.Airfoils;

var profile = new Naca4Profile("2412");
var point = profile.SamplePoint(0.5f); // координаты верхней и нижней поверхности
var polar = profile.EvaluatePolar(1_000_000f, 0.1f); // число Рейнольдса и число Маха
```

Для расчёта крыла через Unity Jobs профиль передаётся в сечение через `profile.CreateRuntimeProfile()` и `runtimeProfile.ConfigureSlice(ref slice)`. Runtime-профиль владеет выделенной памятью: его можно освободить через `Dispose` только после завершения всех использующих его заданий и прекращения использования соответствующих сечений.

## Управляющая поверхность

`StandardFlap` содержит перенесённый runtime-расчёт `StandardFlapScript` SP2: по входу управления вычисляет поворот поверхности и изменяет поляры затронутых сечений, включая максимальный коэффициент подъёмной силы и момент. Угол задаётся в градусах; для входа предусмотрен диапазон от −1 до 1. Поверхность не создаёт меш и не получает управление из игры самостоятельно.

```csharp
// Границы поверхности и координаты шарнира задаются в системе координат сечений крыла.
var flap = new StandardFlap(maxDeflectionDegrees, spanRange, hingePositions);
frame.ControlSurfaces[0] = flap.CreateWrapper(
    sliceStart, sliceCount, controlIndex, transformIndex,
    firstSliceCoverage, lastSliceCoverage);
frame.Controls[controlIndex] = controlInput;
frame.ForceScale = 1f;
frame.LiftScale = 1f;
frame.ZeroLiftDragScale = 1f;
frame.ViscousLiftDragMultiplier = 1f;
var handle = WingPhysicsPipeline.Schedule(in frame, solver);
handle.Complete();
// frame.SurfaceTransforms[transformIndex] содержит рассчитанный поворот.
```

`spanRange` содержит координаты начала и конца поверхности по размаху; `hingePositions` — координаты шарнира у этих двух концов в той же системе, что и `SliceData.ZRange`. Вызывающий код создаёт и заполняет массивы `frame`, передаёт доли покрытия первого и последнего сечения и применяет рассчитанный transform к модели. Масштабы сил в примере выставлены в `1`: нулевые значения по умолчанию обнуляют соответствующие силы. `StandardFlap` владеет данными функции: вызвать `Dispose()` можно только после завершения всех заданий и прекращения использования созданных ею wrapper. Перед повторным запуском с тем же wrapper объект должен оставаться живым.

## Раздвижная тормозная поверхность

`BrakeFlap` переносит runtime-расчёт `BrakeFlapScript` SP2. Он принимает два соседних элемента массива управления: отклонение основной поверхности от −1 до 1 и раскрытие тормоза от 0 до 1. Результат записывается в три соседних transform: основная поверхность, верхняя створка, нижняя створка.

```csharp
var brake = new BrakeFlap(maxFlapDegrees, maxTopDegrees, maxBottomDegrees,
    brakeSpeed, spanRange, hingePositions);
frame.ControlSurfaces[surfaceIndex] = brake.CreateWrapper(
    sliceStart, sliceCount, controlStart, transformStart,
    firstSliceCoverage, lastSliceCoverage);
frame.Controls[controlStart] = flapInput;
frame.Controls[controlStart + 1] = brakeInput;
```

`brakeSpeed` измеряется в долях полного раскрытия в секунду; углы задаются в градусах. Диапазоны верхнего и нижнего угла — от 0 до 90°, причём хотя бы один из них должен быть больше нуля: оригинальная формула делит на синус их среднего. Входы и массивы подготавливаются вызывающим кодом; runtime не создаёт меш и не подключается к управлению игры самостоятельно.

Каждый экземпляр `BrakeFlap` содержит собственное изменяемое состояние раскрытия и создаёт один wrapper. Для каждой поверхности нужен отдельный экземпляр. Использующие его задания должны выполняться последовательно; `Dispose()` допускается только после их завершения и прекращения использования wrapper. Таблицы аэродинамики инициализируются общим кодом для `StandardFlap` и `BrakeFlap`.

Это ядро физики, а не полный JWing Designer: `JWingScript`, `JWingData` и создание геометрии в проект пока не включены. Unity, Burst, Collections и Mathematics нужны во время работы; lifting-line также использует `MathNet.Numerics`. Работа в Unity и совместимость с Nuclear Option пока не проверялись.

## Первый расчёт в Nuclear Option

`AeroPart2` содержит поле `NACA`. `0000` отключает его аэродинамические силы; четырёхзначный профиль с ненулевой толщиной включает расчёт. На каждом физическом шаге используются текущая `wingArea`, `liftNormal`, центр подъёмной силы, скорость точки относительно ветра и атмосфера SP2. Для первого эксперимента хорда принята равной 1 м; разбиение на сечения, индуктивные эффекты и управляющие поверхности ещё не подключены. Ошибки профиля выводятся в лог игры.

Для сборки DLL мода библиотеку SP2 нужно собирать с Unity DLL Nuclear Option, а путь к `MathNet.Numerics.dll` указать отдельно через `-p:MathNetPath=...`. При установке `SP2JWing.Physics.dll` и `MathNet.Numerics.dll` находятся рядом с `NuclearExplorer.Rotor.dll`.

Код SP2 восстановлен из игровой сборки с помощью ILSpy; имена локальных переменных и представление сгенерированного компилятором кода могут отличаться от исходных.
