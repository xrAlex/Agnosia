# Agnosia: техническое описание

## Назначение

**Agnosia** изолирует Android-приложения в рабочем профиле и помогает держать их в выключенном состоянии, пока пользователь ими не пользуется. Основная идея простая: приложение, которому не стоит доверять полностью, переносится в отдельную Android-среду, запускается только по явному действию пользователя и после завершения сессии снова скрывается политикой рабочего профиля.

Приложение не пытается заменить системную безопасность Android. Оно собирает несколько системных механизмов в один управляемый сценарий:

| Возможность | Что делает Agnosia |
| --- | --- |
| Рабочий профиль | Создаёт управляемую область Android и становится владельцем профиля. |
| Изоляция приложений | Копирует приложения в рабочий профиль, скрывает их и ограничивает запуск. |
| Виджеты | Показывают рабочие приложения и их состояние, запускают приложения и завершают сеансы изоляции. |
| Автозаморозка | Отслеживает момент, когда пользователь покинул приложение, и снова скрывает его. |
| VPN-сценарии | Может временно отключить активный VPN перед запуском рабочего приложения и вернуть его после заморозки. |
| Lockdown | Может блокировать интернет выбранным приложениям рабочего профиля через always-on VPN lockdown. |
| Анализ разрешений | Показывает риск по комбинациям разрешений, специальных доступов и runtime-состояний. |
| Диагностика | Ведёт ограниченный журнал событий и показывает состояние рабочего профиля. |
| File Shuttle | Даёт DocumentsUI SAF-доступ к файлам второго профиля через системные content URI. |

## Архитектура

### Управление разрешениями выбранного приложения

`AppPermissionsViewModel` загружает отдельный актуальный список через `IAppCommandService.LoadAppPermissionsAsync`; список инвентаря и каталог оценки риска для этой цели не используются. `AndroidAppPermissionReader` получает `PackageInfo.RequestedPermissions` с `GET_PERMISSIONS`, включая разрешения OEM и сторонних пакетов, читает `PermissionInfo` для уровня защиты, а состояние выдачи — из соответствующего `RequestedPermissionsFlags`. Неполученное состояние не подменяется на «не выдано». Названия и краткие описания вынесены в `AppPermissionDictionary`: он покрывает публичные разрешения Android из локального SDK и [справочника Manifest.permission](https://developer.android.com/reference/android/Manifest.permission), разрешения [Health Connect](https://developer.android.com/reference/android/health/connect/HealthPermissions), [Ad Services](https://developer.android.com/reference/android/adservices/common/AdServicesPermissions) и проверенные разрешения старых APK. Health Connect доступен с Android 9 через отдельное приложение. Для разрешений вне словаря UI показывает «Неизвестное разрешение», сохраняя техническое имя для поиска и диагностики. Доступность отзыва определяется Android, а не словарём. Выданные разрешения без действия отзыва получают пометку «нельзя отозвать» рядом со статусом.

В рабочем профиле чтение идёт через аутентифицированную `QueryAppPermissions` (Provider с Activity fallback), проверяет владельца профиля и выполняется под `HiddenAppSessionConcurrency`. `getPermissionGrantState` дополняет обычное состояние выдачи запретом/выдачей политикой. Обычные и signature-разрешения manifest не получают кнопки изменения; специальные разрешения с `PROTECTION_FLAG_APPOP` читаются через системное отображение `PermissionToOp` и AppOps, а при недоступности данных получают неизвестный статус. Закрытые системные permission flags не читаются через reflection.

`SetAppPermissionDeniedAsync` передаёт ровно одно разрешение существующим подписанным Activity-маршрутом `RevokeRuntimePermissions`, с `ExtraClearPermissionPolicy` для снятия запрета. Рабочая сторона заново проверяет, что разрешение запрошено пакетом и имеет runtime-уровень защиты. Используются только `DENIED` и `DEFAULT`, автоматической выдачи нет. Успех требует положительного результата setter и подтверждённого состояния DPM; отсутствие обычного grant само по себе не подтверждает постоянный запрет. Если Android отвергает системно закреплённое разрешение, ошибка возвращается в UI. При временном показе скрытого приложения сохраняется существующий механизм восстановления скрытого состояния. Кэш инвентаря сбрасывается после попытки изменения.

Для разового отзыва `RevokeAppPermissionAsync` использует тот же подписанный маршрут с `ExtraRevokeWithoutPolicy`. Он доступен только для фактически выданного runtime-разрешения приложения с target SDK 23+, подтверждается повторной проверкой в рабочем профиле и последовательно устанавливает `DENIED`, затем `DEFAULT`. Проверяется и сброс политики, и фактическое отсутствие grant через `PackageManager.checkPermission`; при отказе Android UI перечитывает реальное состояние. После начала операции обе записи политики выполняются без отмены посередине. `DEFAULT` отдельно не отзывает уже выданный доступ, а для старых target SDK Android может оставить permission grant и лишь блокировать AppOp, поэтому им разовый отзыв не предлагается. Список сортируется в UI по уровню защиты: runtime, специальный доступ, остальные manifest, неизвестные; выданные выше остальных внутри каждой группы.

Список обновляется при раскрытии раздела, возврате в Agnosia, вручную в рабочем профиле и после попытки изменения, включая неуспешную. Во время операции команды заблокированы; при ошибке перечитывания старые строки удаляются. В рабочем профиле поиск работает по локализованной подписи и полному имени разрешения. В личном профиле каждая строка показывает только название, техническое имя и описание; поиск, счётчик и ручное обновление скрыты.

Основание поведения: [Android DevicePolicyManager](https://developer.android.com/reference/android/app/admin/DevicePolicyManager#setPermissionGrantState(android.content.ComponentName,%20java.lang.String,%20java.lang.String,%20int)), [PackageInfo](https://developer.android.com/reference/android/content/pm/PackageInfo#requestedPermissions), [PermissionInfo](https://developer.android.com/reference/android/content/pm/PermissionInfo), [AppOpsManager](https://developer.android.com/reference/android/app/AppOpsManager).

Проект разделён на три прикладных слоя и отдельный тестовый проект. Общий Avalonia-слой не знает деталей Android API, а Android-проекты предоставляют платформенную реализацию через bridge-интерфейсы.

```text
┌────────────────────────────────────────────────────────────┐
│ Agnosia                                                     │
│ Shared Avalonia UI, ViewModels, Models, Services            │
│                                                            │
│ Views (AXAML) → DashboardWorkspaceViewModel → IPlatformBridge│
└──────────────────────────────┬─────────────────────────────┘
                               │
┌──────────────────────────────▼─────────────────────────────┐
│ Agnosia.Android.Api                                         │
│ Android API wrappers и wire-контракты                       │
│                                                            │
│ AgnosiaActions / AndroidCommandContract                     │
│ ├─ AppServiceModel / AppInventoryPayloadPager               │
│ ├─ AndroidIntentApi / AndroidPolicyApi                      │
│ ├─ AndroidProvisioningApi / AndroidPackageApi               │
│ ├─ AndroidPermissionApi / AndroidVpnApi                     │
│ └─ StorageKeys / AndroidSettingsContract                    │
└──────────────────────────────┬─────────────────────────────┘
                               │
┌──────────────────────────────▼─────────────────────────────┐
│ Agnosia.Android                                             │
│ Android bridge, orchestration, services, receivers          │
│                                                            │
│ AndroidPlatformBridge, Dashboard/Permission/App coordinators│
│ MainActivity, DummyActivity, ProxyActivity                  │
│ OverlayVpnService, LockdownVpnService                       │
│ HiddenAppSessionMonitorService                              │
│ WorkProfileLockFreezeService, DeviceAdmin/Boot receivers    │
└────────────────────────────────────────────────────────────┘
```

| Проект | Target framework | Ответственность |
| --- | --- | --- |
| `Agnosia` | `net11.0` | UI на Avalonia, MVVM, модели, общий журнал, состояние экрана и команд. |
| `Agnosia.Android.Api` | `net11.0;net11.0-android` | Общие контракты команд, переносимые DTO и тонкие Android API wrappers без сервисов и бизнес-логики. |
| `Agnosia.Android` | `net11.0;net11.0-android` | Android-реализация bridge-слоя, orchestration, локальное хранение, сервисы, receiver-ы и профильные Activity. |
| `Agnosia.Unit` | `net11.0` | Unit-тесты view model, командных контрактов, риск-анализа и state machine. |

Для сборки нужны .NET 11 SDK с рабочей нагрузкой `android`, JDK 25 (как в CI), Android SDK Platform 37.0 и Build-Tools 37.0.0. Версию C# определяет целевая платформа (C# 15). Для локальной сборки можно разместить SDK в `.dotnet`, Android SDK в `.android_sdk`, а JDK в `.android_jdk/25` или `.android_jdk`.

```powershell
dotnet workload restore Agnosia.sln
dotnet build Agnosia.sln -c Release
dotnet test --project Agnosia.Unit/Agnosia.Unit.csproj -c Release --no-build
```

Если SDK установлен в папке проекта, запускайте восстановление рабочей нагрузки через `.\.dotnet\dotnet.exe workload restore Agnosia.sln`. При отдельном восстановлении пакетов для Release используйте `dotnet restore Agnosia.sln -p:Configuration=Release`, чтобы загрузить инструменты ReadyToRun. Если в NuGet не настроены источники, добавьте к команде восстановления `--source https://api.nuget.org/v3/index.json`.

Минимальная версия Android — API 31. Универсальный APK на CoreCLR включает `armeabi-v7a`, `arm64-v8a` и `x86_64`. Поддержка 32-битного x86 в .NET 11 отсутствует.

Ключевой контракт приложения - `IPlatformBridge`. Он объединяет шесть сервисных интерфейсов:

| Интерфейс | Для чего используется |
| --- | --- |
| `IDashboardPlatformService` | Загружает состояние устройства, рабочего профиля и список приложений. |
| `IPermissionPlatformService` | Читает и запрашивает системные разрешения. |
| `IOnboardingPlatformService` | Сохраняет завершение первичной настройки. |
| `IAppCommandService` | Выполняет операции над приложениями: копирование, удаление, запуск и скрытие. |
| `ISettingsPlatformService` | Сохраняет настройки приложения. |
| `IWidgetPlatformService` | Читает экземпляры виджетов и приложения, сохраняет выбор, запрашивает добавление через лаунчер. |
| `IPlatformEventLogReader` | Возвращает системные события и строку диагностики устройства. |

В Android-сборке `ServiceRegistry.PlatformBridge` указывает на singleton `AndroidPlatformBridge.Instance`. Если общий проект запущен вне Android, используется `UnsupportedPlatformBridge`.

Запуск отличается по профилям. В личном профиле `AndroidApp` и `MainActivity` инициализируют `AgnosiaRuntime`, `LocalStorageManager`, `SettingsManager`, Android bridge и стартовую тему. В рабочем профиле тот же APK может стартовать как profile owner, но основной UI подавляется: `MainActivity` применяет политики рабочего профиля, запускает сервис блокировочной заморозки и сразу закрывается. Поэтому пользовательский интерфейс существует только в личном профиле, а рабочая копия приложения используется как управляющий агент.

## Поток данных в UI

Главная view model - `DashboardWorkspaceViewModel`. Она не вызывает Android API напрямую. Вместо этого она работает с `IPlatformBridge`, хранит состояние экрана и преобразует снимки платформы в view model карточек приложений.

```text
Пользователь
   │
   ▼
AXAML View
   │ binding / command
   ▼
DashboardWorkspaceViewModel
   │
   ├─ LoadDashboardAsync()
   ├─ LoadAppInventoryAsync()
   ├─ RequestPermissionAsync()
   └─ Clone / Launch / Freeze / Uninstall
        │
        ▼
IPlatformBridge → AndroidPlatformBridge → Android API / профильные команды
```

Инвентарь приложений грузится отдельно от основного состояния. Это делает стартовый экран быстрее: сначала отображается состояние профиля и настроек, затем по необходимости подгружается список приложений и иконки. Поиск обновляется с debounce, настройки сохраняются с задержкой, а иконки загружаются пачками и с повторными попытками.

## Экранная модель

UI собран вокруг одного рабочего пространства и нескольких overlay-окон. Это важно для навигации: пользователь не переходит между отдельными Activity, почти вся работа остаётся внутри Avalonia.

| Экран / overlay | Что показывает | Главные команды |
| --- | --- | --- |
| `OverviewSectionView` | Состояние профиля, общий статус, количество приложений и изолированных пакетов. | Обновление состояния через dashboard snapshot. |
| `AppsSectionView` | Каталог личного и рабочего профиля, поиск, risk badge и карточки приложений. | Копировать, переместить, открыть, скрыть, удалить, runtime-разрешения. |
| `ModulesSectionView` | Список File Shuttle, Lockdown, VPN Guard и Risk Engine с состояниями. | Открыть детали и включить или выключить модуль. |
| `SettingsSectionView` | Разрешения, тема, транспорт команд, поведение каталога и логирование. | Сохранение настроек с debounce. |
| `WidgetSettingsOverlayView` | Состав и оформление каждого виджета. | Добавить, обновить список, выбрать приложения, изменить порядок и сохранить. |
| `OnboardingOverlayView` | Первичная настройка: приветствие, рабочий профиль, разрешения, финальный шаг. | Создать профиль, запросить доступы, завершить настройку. |
| `PermissionsOverlayView` | Детальный список системных доступов. | Открыть нужный экран Android-настроек. |
| `AppControlOverlayView` | Действия над выбранным приложением и детали риска разрешений. | Операции из `IAppCommandService`. |
| `ModuleDetailsOverlayView` | Описание модуля, требования и доступные действия. | Переключить модуль, открыть Files, выбрать клиент VPN Guard. |
| `LogOverlayView` | Журнал событий и строка диагностики устройства. | Просмотр и очистка через настройки логирования. |
| Work profile recovery overlay | Ошибка или потеря рабочего профиля. | Открыть настройки профиля или начать онбординг заново. |

Нижняя навигация переключает секции `Overview`, `Apps`, `Modules` и `Settings`. Overlay-окна накладываются поверх текущей секции и не создают отдельную Android-навигацию.

Системная «Назад» обрабатывается через `TopLevel.BackRequested` в `MainView`: `TryHandleBack()` закрывает только верхнее доступное overlay в порядке recovery → карточка приложения → модуль → разрешения → журнал. Онбординг не закрывается этим обработчиком; без overlay событие передаётся платформе. Подписка снимается при отсоединении view. Кнопки с составным содержимым имеют явное `AutomationProperties.Name`, включая локализованные подписи действий.

## Рабочий профиль

Основной механизм изоляции - **Android Work Profile**. Agnosia запускает `DevicePolicyManager.ActionProvisionManagedProfile`, передаёт административный компонент и ключ аутентификации, а после создания профиля проверяет, что приложение действительно стало profile owner.

```text
Личный профиль
   │ StartProvisioningAsync()
   ▼
Android Managed Profile Provisioning
   │ создаёт рабочий профиль
   ▼
Рабочий профиль
   │ DummyActivity / DeviceAdminReceiver
   ▼
Agnosia проверяет profile owner и применяет политики
```

После успешной настройки рабочий профиль используется для:

| Задача | Android API |
| --- | --- |
| Скрыть или восстановить приложение | `DevicePolicyManager.setApplicationHidden(...)` |
| Включить системное приложение в рабочем профиле | `DevicePolicyManager.enableSystemApp(...)` |
| Управлять межпрофильным взаимодействием | `DevicePolicyManager.setCrossProfilePackages(...)` |
| Запретить отдельное runtime-разрешение / снять запрет | `DevicePolicyManager.setPermissionGrantState(DENIED / DEFAULT)` с проверкой возвращённого результата и чтением политики |
| Применить ограничения профиля | Device policy и user restrictions через `AgnosiaUtilities` |

Если профиль удалён, недоступен или больше не управляется Agnosia, состояние переводится в один из вариантов `WorkProfileRecoveryKind`. UI показывает пользователю, что нужно удалить профиль, повторить настройку или перезапустить онбординг.

Во время провижининга Agnosia создаёт 32-байтный ключ, сохраняет его в личном профиле и передаёт в рабочий профиль через `DevicePolicyManager.ExtraProvisioningAdminExtrasBundle`. `AgnosiaDeviceAdminReceiver` в рабочем профиле сохраняет этот ключ, вызывает `setProfileEnabled`, регистрирует межпрофильные intent-фильтры и применяет ограничения. Личный профиль записывает факт провижининга через `ManagedProfileProvisionedReceiver` или финальную команду `FinalizeProvision`; если Android передал `UserHandle`, дополнительно сохраняются handle и serial рабочего пользователя.

Проверка профиля не ограничивается одним флагом. `AndroidWorkProfileDiagnosticsReader` смотрит на `UserManager`, quiet mode, состояние запуска пользователя, сохранённый serial и доступность DPM cross-profile target. После этого `AndroidProfileCommandGateway` выполняет `ProfilePing` через `AndroidCommandCenter`: в автоматическом режиме сначала через Provider, а при допустимом сбое через подписанный `DummyActivity`, который открывается системным DPM intent-forwarder. Activity-result подписывается HMAC вместе с `correlationId`, видом команды и Android result code, а gateway при несовпадении любого поля завершает запрос fail closed. Отдельного silent service и автоматической ротации потерянного ключа нет: при отсутствии ключа профиль требует повторной настройки. Если версия APK в рабочем профиле отличается от личной, `AndroidDashboardReader` пытается обновить Agnosia в рабочем профиле через тот же package-install поток.

### Восстановление системных компонентов рабочего профиля

При создании профиля и повторном применении политик, в том числе после `MY_PACKAGE_REPLACED`, `AndroidStartup` вызывает `WorkProfileSystemComponents.TryEnsure` после `EnforceUserRestrictions`. Проверка выполняется в управляемом профиле, владельцем которого является Agnosia. Для поиска используются сведения PackageManager текущего пользователя, включая отсутствующие у него системные пакеты. Модель устройства и название прошивки не учитываются.

| Функция | Условия выбора системного пакета |
|---|---|
| NFC | Устройство поддерживает NFC, на Android 15+ нет запрета радиомодуля. Среди обладателей `DISPATCH_NFC_MESSAGE` ищется служба с `android.uid.nfc` и собственными запросами `DISPATCH_NFC_MESSAGE` и `NFC_HANDOVER_STATUS` в манифесте. |
| Выбор документов | Один локальный пакет поддерживает [открытие, создание и выбор каталога](https://developer.android.com/training/data-storage/shared/documents-files) и запрашивает `MANAGE_DOCUMENTS`. Межпрофильные перенаправления исключаются. Монитор сессии распознаёт зарегистрированный экран выбора, его `activity-alias` и целевой экран. Соседние внутренние окна того же пакета могут продолжить активный выбор до выхода из него. |
| Локальные документы | Провайдер `com.android.externalstorage.documents` с защитой чтения и записи через `MANAGE_DOCUMENTS`. |
| Загрузки и медиахранилище | Поставщик `downloads` или `media` в одном системном пакете с соответствующим защищённым провайдером `com.android.providers.downloads.documents` или `com.android.providers.media.documents`. |
| WebView | При поддержке WebView и отсутствии [текущего движка](https://developer.android.com/reference/android/webkit/WebView#getCurrentWebViewPackage()) проверяется [конфигурация прошивки](https://android.googlesource.com/platform/frameworks/base/+/master/core/res/res/xml/config_webview_packages.xml). Восстанавливается единственный системный поставщик с `availableByDefault="true"` и метаданными `com.android.webview.WebViewLibrary`. При отсутствии ресурса или наличии у пакета ярлыка либо обработчика веб-ссылок проверка завершается без установки. |

`WorkProfileSystemComponentPolicy` проверяет системный флаг и состояние пакета перед вызовом [DevicePolicyManager.enableSystemApp](https://developer.android.com/reference/android/app/admin/DevicePolicyManager#enableSystemApp(android.content.ComponentName,%20java.lang.String)). Установленные, отключённые, приостановленные и скрытые пакеты пропускаются. Agnosia не снимает скрытие и не меняет состояние отдельных компонентов. После вызова проверяется [FLAG_INSTALLED](https://developer.android.com/reference/android/content/pm/ApplicationInfo#FLAG_INSTALLED). Отказ Android не прерывает проверку остальных служб. Недоступные или неоднозначные кандидаты пропускаются. Полное удаление системного пакета для пользователя через ADB может выглядеть так же, как отсутствие при создании профиля.

На OnePlus с Android 17 отсутствие `com.android.nfc` привело к ошибке `Own package not found for user` и пропуску служб эмуляции карт рабочего профиля. Их регистрацию и приоритет активного приложения определяет Android. Agnosia не запрашивает разрешение NFC и не назначает кошелёк. Правило межпрофильного взаимодействия для Сбера действует независимо.

Подтверждение установки не гарантирует немедленного запуска службы. На эмуляторах Android 15 и 17 после принудительного удаления и возврата MediaProvider раздел рабочего профиля подключился при следующем запуске профиля. На Android 12 DownloadProvider может использовать общий процесс с MTP. Поэтому пакет загрузок проверяется до остальных файловых служб. Agnosia не останавливает системные процессы и не перезапускает профиль.

### Создание через root

Третий путь онбординга: `StartDirectProvisioningCommand` → `IOnboardingPlatformService.StartDirectProvisioningAsync` → `AndroidProvisioningCoordinator` → `DirectProfileProvisioningWorkflow`. Все способы создания используют общий запрет одновременного запуска. Root-путь проверяет `su` через `id -u` и не зависит от `IsProvisioningAllowed` для системного мастера.

`AndroidRootCommandRunner` выполняет команды вне UI-потока с отдельным ограниченным чтением stdout/stderr. Внутри root-сеанса `timeout -s KILL 75` ограничивает время команды, внешний таймаут ожидания составляет 90 секунд. До подтверждения запуска этого сеанса в stdin передаётся только безопасный маркер; задержанное разрешение `su` после отмены не может запустить изменение системы. После отправки команды runner ждёт завершения привилегированного процесса и обоих потоков; отмена останавливает следующие команды. Секрет передаётся через stdin, отсутствует в аргументе `su -c` и не включается в логи или ошибки UI.

Последовательность: `dumpsys user` / `dpm list-owners`, `pm create-user --profileOf … --managed Agnosia`, `pm install-existing --user …`, проверка `pm path`, `dpm set-profile-owner`, повторная проверка владельца, `am start-user -w` и адресный broadcast завершения настройки. Команды `pm`/`dpm`/`am` выполняются через `exec /system/bin/cmd package|device_policy|activity`: это сохраняет PID фактического клиента Android для [реализации timeout в Android 12](https://android.googlesource.com/platform/external/toybox/+/refs/heads/android12-release/toys/other/timeout.c), которая завершает непосредственного потомка. Использование `install-existing` сохраняет установленный APK, включая split APK, и избегает повторной установки личной копии. Глобальные ограничения числа пользователей и проверка APK не меняются.

`DirectProfileProvisioningCommands` проверяет формат shell-ответов. Parent ID берётся из пользователя процесса приложения. ID созданного профиля сверяется с managed-флагом, parent ID и serial пользователя из `dumpsys user`. В `direct_profile_provisioning` синхронно сохраняются версия формата, parent ID/serial, profile ID/serial и этап; ключ сохраняется той же транзакцией preferences. При повторном запуске продолжается только собственная настройка с совпадающей идентичностью и ожидаемым владельцем. Профиль с повторно использованным числовым ID, неизвестным serial или другим владельцем не принимается. После частичного сбоя профиль сохраняется для повторной попытки либо ручного удаления; автоматического удаления пользователей нет.

`DirectProfileSetupReceiver` не экспортируется. Root адресует его явно в созданном пользователе, с включением остановленного пакета. Receiver проверяет managed-профиль, владельца, целевой user ID и формат ключа; существующий ключ допускает только повтор того же значения. Затем синхронно сохраняет ключ, вызывает `AndroidStartup.EnforceWorkProfilePolicies(context, true)` и возвращает подтверждение. Успех требует подтверждения receiver и свежего подписанного `ProfilePing` с проверкой владельца. Пока журнал не завершён, dashboard сохраняет ключ и состояние восстановления и не объявляет профиль готовым, даже если частично настроенная копия уже отвечает.

Перед каждой командой, изменяющей состояние системы, журнал получает `AwaitingReboot` и текущий `Settings.Global.BootCount`. Только подтверждённый результат снимает эту отметку. При таймауте, разрыве root-сеанса или смерти приложения повторная попытка заблокирована до следующей загрузки устройства: Binder-сервис Android мог принять команду до завершения shell-клиента. Обычное и офлайн-создание проверяют ту же отметку перед очисткой журнала и сменой ключа. После перезагрузки снова проверяются serial, parent и владелец; профиль без достоверно сохранённой идентичности требует ручного восстановления. Журнал `Complete` при ещё существующем профиле запрещает повторную настройку готового профиля.

Форматы команд проверены по [AOSP PackageManagerShellCommand](https://android.googlesource.com/platform/frameworks/base/+/refs/heads/android12-release/services/core/java/com/android/server/pm/PackageManagerShellCommand.java), [DevicePolicyManagerServiceShellCommand](https://android.googlesource.com/platform/frameworks/base/+/refs/heads/android12-release/services/devicepolicy/java/com/android/server/devicepolicy/DevicePolicyManagerServiceShellCommand.java) и [ActivityManager](https://android.googlesource.com/platform/frameworks/base/+/refs/heads/android12-release/core/java/android/app/ActivityManager.java). На прошивке с неизвестным форматом ответов операция останавливается с ошибкой этапа. Проверка на устройстве с root необходима для подтверждения совместимости конкретного `su` и прошивки.

## Модель угроз

Agnosia проектируется как инструмент снижения поверхности доступа для приложений, которые пользователь вынужден держать на устройстве. Защита строится вокруг изоляции профиля, ограничения фоновой жизни приложения и контроля системных доступов.

| Что считается угрозой | Как Agnosia снижает риск |
| --- | --- |
| Приложение постоянно работает в фоне | Рабочая копия скрывается через device policy после использования. |
| Приложение видит личное окружение пользователя | Рабочий профиль отделяет данные, аккаунты и часть системного контекста от личного профиля. |
| Приложение использует чувствительные разрешения | UI показывает риск-комбинации и позволяет отозвать runtime-разрешения у рабочих приложений. |
| Приложение проверяет активный VPN | Перед запуском рабочей копии Agnosia может временно отключить VPN и вернуть его после заморозки. |
| Приложению не нужен интернет | Lockdown оставляет выбранный рабочий пакет внутри технического always-on VPN без forwarding, а остальные рабочие приложения выводит в direct-network allowlist. |
| Приложение взаимодействует между профилями | Agnosia задаёт allowlist для запроса согласия на cross-profile interaction; фактический доступ зависит от системного согласия и других политик Android. |
| Команда приходит не из доверенного профиля | Межпрофильные команды подписываются HMAC и имеют ограниченный срок действия. |

Вне зоны ответственности остаются серверная сторона приложения, данные, которые пользователь вводит вручную, скриншоты внутри самого приложения, сетевое поведение во время активной сессии и уязвимости Android/прошивки.

## Межпрофильные команды

Команда `AndroidCommandCenter` считается успешной только при выполнении в запрошенном Android-профиле. Локальные команды используют `DirectLocal`. Для неинтерактивных команд рабочего профиля `ProviderCommandClient` получает клиента через `AcquireUnstableContentProviderClient` по URI целевого пользователя. После `Call` клиент всегда закрывается. При остановке рабочего профиля во время запроса Android может завершить рабочий процесс без завершения личного. Если результат уже отправленной операции изменения неизвестен, Agnosia не повторяет её через Activity.

После `DeadObjectException` разрешён один повтор чтения с тем же подписанным запросом и исходным сроком действия. Изменяющие команды не повторяются. Временный разрыв связи и тайм-аут проверки канала не блокируют последующие обращения к доступному профилю.

Режим `Activity` передаёт подписанную команду в `DummyActivity` через системный DPM intent-forwarder. Режим `Авто` сначала выбирает Provider и при безопасном сбое переходит на Activity. В ручных режимах смены транспорта нет. Маршрут определяется при запуске команды из очереди. Если пользователь переключил `Авто` на ручной `Provider` во время вызова Provider, переход на Activity отменяется. Разрешение `INTERACT_ACROSS_PROFILES`, `BindServiceAsUser` и Messenger-service для команд не используются.

`DummyActivity` строит `AndroidCommandExecutionContext` из собственного контекста Activity/профиля и вызывает общий обработчик команд через `AndroidCommandHandlerExecutor`; Provider использует те же обработчики в рабочем профиле. Для первого предоставления постоянного URI-доступа Provider открывает `DummyActivity`, даже если выбран ручной Provider. Повторные команды с действующим доступом идут через URI. Activity использует отдельную non-dimmed translucent theme, чтобы переход не затемнял экран во время коротких команд.

`ProviderCommandPolicy` допускает чтение приложений, иконок, разрешений, журнала и состояния пакета, а также скрытие/показ пакета, очистку журнала и синхронизацию настройки. Установка и удаление APK, запуск приложения и изменение политики его разрешений остаются в Activity-маршруте. Ручной режим `Provider` не переключается на Activity для неподдерживаемой команды; интерактивные операции вне `AndroidCommandCenter` сохраняют собственный Activity-поток.

`CommandProvider` не экспортирован для произвольных приложений. Первый подписанный `ProfilePing` через Activity выдаёт личной копии постоянный URI-доступ к рабочему профилю. При каждом вызове Provider проверяет UID вызывающего приложения, write-доступ к URI, родство профилей, статус profile owner и HMAC-запрос с идентификаторами пользователей, поколением профиля и сроком действия. Ответ также подписывается и сверяется с исходным запросом. Протокол ограничивает размер сообщения 256 КиБ, число иконок в одном запросе 24 и число одновременных вызовов двумя; `ProviderReplayStore` подавляет повторное выполнение запроса с тем же `correlationId` в рамках процесса.

Синхронизация булевых настроек рабочего профиля (`SynchronizePreference`) также проходит через `AndroidCommandCenter`. Provider применяет её в рабочем профиле через URI, а Activity — через `DummyActivity`. Команда изменяет состояние, поэтому `Авто` повторяет её через Activity только при подтверждённом сбое до выполнения Provider.

Каждый результат команды фиксирует запрошенный профиль, фактический профиль выполнения, транспорт, цепочку fallback и источник контекста. Несовпадение запрошенного и фактического профиля считается ошибкой команды.

HMAC сериализует иконки по байтам (Base64), вложенные Bundle — рекурсивно с сортировкой ключей. `Parcelable.ToString()` не используется для подписи данных: его представление меняется при передаче между процессами. Неизвестный тип подписанного extra отклоняется.

Callback PackageInstaller связан с отдельным operation ID в extras и data URI explicit PendingIntent. Владельцем остаётся Activity установки/удаления, в том числе пока поверх неё открыт системный диалог; query-Activity не может получить чужой результат. Для установки окончателен статус PackageInstaller, а не результат экрана подтверждения. Для удаления Android может вернуть Activity `Canceled` даже после успеха, а при настоящей отмене не прислать broadcast: после закрытия подтверждения сверяется флаг `Installed`, включая записи удалённых пакетов. Отсутствующий пакет подтверждает успех; оставшийся пакет приводит к восстановлению прежнего скрытого состояния и сообщению об отменённом/отклонённом удалении. Обычные изменения конфигурации обрабатываются без пересоздания этой прозрачной Activity.

На Android 14+ при расхождении запрошенного hidden с фактическим состоянием выполняется одна попытка повторного применения политики: сначала устанавливается наблюдаемое состояние, затем требуемое. Это обходит сохранённую, но фактически не применённую policy: повтор одинакового значения в policy engine может ничего не менять. Успех по-прежнему требует `IsApplicationHidden == requested`; подтверждённо скрытое приложение ради повтора не раскрывается. Этим адаптером пользуются ручные команды и монитор автозаморозки. Основание: [DevicePolicyEngine Android 15](https://github.com/aosp-mirror/platform_frameworks_base/blob/android-15.0.0_r1/services/devicepolicy/java/com/android/server/devicepolicy/DevicePolicyEngine.java) и [системный обработчик результата удаления](https://github.com/aosp-mirror/platform_frameworks_base/blob/android-15.0.0_r1/packages/PackageInstaller/src/com/android/packageinstaller/UninstallUninstalling.java).

```text
Android command
   │ AndroidCommandEnvelope(kind, targetProfile, priority, payload)
   ▼
AndroidCommandCenter
   ├─ DirectLocal для личного профиля
   └─ Work: Provider → content:// URI → CommandProvider → AndroidCommandHandlerExecutor
            Activity → DPM intent-forwarder → DummyActivity → AndroidCommandHandlerExecutor
```

Установка и удаление APK, запуск приложения и изменение политики его разрешений требуют Activity-потока. Заморозка и восстановление пакета идут через командный центр и могут выполняться через Provider:

```text
ViewModel
   │ IAppCommandService.SetFrozenAsync(app, true)
   ▼
AndroidAppCommandCoordinator
   │ SetPackageHiddenInWorkProfileAsync
   ▼
AndroidCommandCenter
   ├─ Provider → CommandProvider
   └─ Activity → подписанный DummyActivity
   ▼
SetPackageHiddenCommandHandler → проверка hidden-состояния
   ▼
Результат команды → ViewModel обновляет состояние
```

Защита команд строится на `AuthenticationUtility`:

| Механизм | Назначение |
| --- | --- |
| 32-байтный ключ | Создаётся при провижининге и хранится локально в обоих профилях. |
| HMAC-SHA256 | Подписывает action, timestamp и значимые extras. |
| TTL подписи | Команда считается свежей только ограниченное время. |
| Специальный callback | Immutable `PendingIntent` подписывает package и `launchId` и возвращает событие заморозки из рабочего профиля в личный без command service. |
| Recovery | Если ключ потерян, межпрофильные команды завершаются fail closed и требуется повторная настройка рабочего профиля. |

`DummyActivity` не выполняет команды без валидной подписи.

Команды разделены по направлениям:

| Направление | Примеры action | Назначение |
| --- | --- | --- |
| Личный → рабочий | `QueryApps`, `InstallPackage`, `ConfigureWorkKeyboard`, `FreezePackage`, `UnfreezeAndLaunch`, `SetCrossProfileInteraction` | Управление приложениями и чтение состояния рабочего профиля. |
| Рабочий → личный | Freeze-callback через подписанный `PendingIntent`, `FinalizeProvision` через Activity | Завершение hidden-сессии и настройки. |
| Локальные | `PackageInstallerCallback` | Обработка callback-ов внутри текущего профиля без cross-profile маршрута. |

`AndroidActivityCommandGateway` отвечает за общий lifecycle команд: подписывает intent, переносит его в нужный профиль через cross-profile forwarder, запускает `DummyActivity` через `StartActivityForResult` и переводит `Result.Ok`/`Result.Canceled` в `OperationResult`. Обычные команды ждут ответ до 30 секунд, настройка клавиатуры — до 2 минут, установка пакетов — до 3 минут. Если `MainActivity` временно не resumed, запросы складываются в небольшую очередь; устаревшие запросы иконок могут быть отброшены, чтобы не перегружать Activity-result канал.

## Системная отправка из рабочего профиля в личный

После явного включения опции рабочая копия Agnosia регистрирует один фильтр `ACTION_SEND` и `ACTION_SEND_MULTIPLE` с `CATEGORY_DEFAULT` и MIME-типом `*/*`. Флаг [`FLAG_PARENT_CAN_ACCESS_MANAGED`](https://developer.android.com/reference/android/app/admin/DevicePolicyManager#FLAG_PARENT_CAN_ACCESS_MANAGED) позволяет личным обработчикам принимать эти запросы из рабочего профиля. Правило охватывает весь профиль, в том числе текст и ссылки. В обратном направлении фильтр не добавляется. [Временные права на URI](https://developer.android.com/reference/android/content/Intent#ACTION_CHOOSER) выдаёт отправитель. Agnosia не читает содержимое, не открывает хранилище и не получает подтверждения доставки.

Android сбрасывает фильтры администратора группой. `AgnosiaUtilities` последовательно восстанавливает служебные маршруты под блокировкой и добавляет фильтр отправки только при включённой опции. Это не меняет список пакетов для межпрофильного взаимодействия и доступ к File Shuttle.

## File Shuttle

File Shuttle - это SAF-мост для передачи файлов между личным и рабочим профилем через системный `DocumentsUI`. Он не выдаёт сторонним файловым менеджерам прямой доступ к чужому `/storage`: Android по-прежнему держит разные storage areas для personal/work профилей, а доступ происходит только через `content://` URI и операции `DocumentsProvider`.

Фича выключена по умолчанию. Для работы нужны:

| Условие | Зачем нужно |
| --- | --- |
| `CrossProfileFileShuttleEnabled` | Пользователь явно включает мост на экране «Модули». |
| `MANAGE_EXTERNAL_STORAGE` в обоих профилях | Локальный сервис каждого профиля может читать и отдавать файлы своего external storage. |
| Включённый provider-компонент | `AgnosiaUtilities.ApplyCrossProfileFileShuttleComponentState(...)` включает `AgnosiaCrossProfileDocumentsProvider` только когда тумблер активен. |
| Зарегистрированные cross-profile actions | `START_FILE_SHUTTLE_PARENT_TO_WORK` и `START_FILE_SHUTTLE_WORK_TO_PARENT` позволяют provider-у подключиться к агенту второго профиля. |

Кнопка «Открыть Files» в карточке модуля открывает личный DocumentsUI по явному действию пользователя.

Кнопка использует `FileShuttleDocuments` и проверяет состояние модуля, профиля и доступ к файлам. При повторном использовании соединения запрос свободного места проверяет, отвечает ли рабочая служба и сохранился ли доступ. При утрате соединения после паузы повторно подключиться через Activity можно из этого явного пользовательского действия.

Основные компоненты:

| Компонент | Профиль | Роль |
| --- | --- | --- |
| `AgnosiaCrossProfileDocumentsProvider` | Текущий профиль, где открыт DocumentsUI | Публикует root второго профиля, отвечает на SAF-запросы `query`, `open`, `create`, `delete`, `isChild`, thumbnail и переиспользует process-wide bridge client. |
| `AgnosiaFileShuttleClientBroker` / `AgnosiaFileShuttleMessengerClient` | Текущий профиль | Держит общий bridge client, поднимает cross-profile bridge, держит callback `Messenger`, отправляет requests и ждёт responses с timeout. |
| `DummyActivity.ActionStartFileShuttle` | Второй профиль | Проверяет HMAC, направление action, тумблер и all-files permission, затем привязывается к локальному service. |
| `AgnosiaFileShuttleService` | Второй профиль | Bound foreground service, который работает только внутри canonical `Environment.ExternalStorageDirectory` и возвращает метаданные, JSON-списки или `ParcelFileDescriptor`. |

Поток запроса:

```text
DocumentsUI в профиле A
   │ SAF вызывает provider Agnosia
   ▼
AgnosiaCrossProfileDocumentsProvider
   │ создаёт callback Messenger
   │ стартует DummyActivity в профиле B
   ▼
DummyActivity в профиле B
   │ проверяет подпись и настройки
   │ bindService(AgnosiaFileShuttleService)
   ▼
AgnosiaFileShuttleService в профиле B
   │ возвращает service Messenger
   ▼
Provider в профиле A
   │ отправляет loadFiles/openFile/createFile/deleteFile
   ▼
DocumentsUI получает SAF rows или ParcelFileDescriptor
```

Для IPC используются `Android.OS.Messenger`, `Message`, `Bundle` и `ParcelFileDescriptor` без `.aidl`. Метаданные файлов передаются JSON-страницами через source-generated `AgnosiaFileShuttleJsonContext`. На странице помещается до 128 записей общим объёмом до 64 КиБ UTF-8. Токен фиксирует снимок каталога, поэтому изменения папки между запросами не сдвигают страницы. Сервис хранит одновременно до четырёх снимков объёмом до 2 млн символов каждый с учётом служебной оценки. Каталоги, которые поместились на одной странице, не занимают место в этом лимите.

На ответ сервиса провайдер отводит две секунды. Для создания и удаления он передаёт срок выполнения по общим для обоих профилей монотонным часам `SystemClock.ElapsedRealtime()`. Сервис проверяет срок при получении запроса и перед каждым изменением, чтобы запоздавшая команда из очереди не изменила файлы. Уже начатое удаление дерева неатомарно. При ошибке или истечении срока часть файлов может быть удалена. Ошибки чтения каталога, открытия, создания и удаления передаются SAF как `FileNotFoundException`.

При открытии существующего файла сервис исключает флаги создания и усечения. Если `ParcelFileDescriptor.ParseMode` вернул флаг `Truncate` (например, для `wt` и `rwt`), провайдер обнуляет файл только после получения дескриптора и проверки отмены. Если ответ пришёл после тайм-аута или запрос отменён до этой проверки, дескриптор закрывается без изменения содержимого.

Binding нужен только для получения service Messenger и сразу освобождается. Сервис завершается после 30 секунд простоя, учитывая открытые файловые дескрипторы, и уведомляет клиентов об отключении; broker освобождает свой поток. Выключение модуля закрывает broker и останавливает сервис. `OnTimeout` снимает foreground-состояние и останавливает сервис. После передачи дескриптора локальная копия освобождается с семантикой `PARCELABLE_WRITE_RETURN_VALUE`, чтобы не сообщать о завершении клиентской передачи раньше её закрытия.

Запуск cross-profile bridge идёт через `PendingIntent`: `AndroidPendingIntentApi.CreateBackgroundActivityStartPendingIntent(...)` задаёт creator-side `SetPendingIntentCreatorBackgroundActivityStartMode(...)`, а `PendingIntent.Send(...)` получает sender-side `SetPendingIntentBackgroundActivityStartMode(...)`. Кнопка открытия Files доступна в личном UI Agnosia: перед открытием bridge подключается асинхронно из видимой `MainActivity`, с отменой и тайм-аутом; системный экран открывается в UI-потоке. `DocumentsProvider` использует подготовленный client. Рабочая копия Agnosia не показывает UI, поэтому для Files рабочего профиля такого пути предварительного подключения нет. Если Files открыт вручную без соединения, чтение каталога сообщает об ошибке; из личного профиля подключение можно повторить через Agnosia.

Границы безопасности:

| Граница | Поведение |
| --- | --- |
| Путь | Service принимает только canonical пути внутри `Environment.ExternalStorageDirectory`; dummy root мапится на этот каталог. |
| Профиль | Action должен соответствовать текущему профилю: parent-to-work выполняется только в work, work-to-parent - только в personal. |
| Доступ | Если File Shuttle выключен или all-files permission не выдан в целевом профиле, bridge возвращает ошибку подключения. |
| Публичный API | Наружу открыт только `DocumentsProvider` с `android.permission.MANAGE_DOCUMENTS`; прямой filesystem bridge не экспортируется. |

## Онбординг и разрешения

Для невыданных Usage Stats и Overlay общий `RestrictedPermissionHelpView` раскрывает инструкцию и кнопку сведений о приложении. Он используется в карточках разрешений и требований модуля; `RestrictedPermissionHelpViewModel` выбирает рабочий профиль для Usage Stats и личный для Overlay. `IPermissionPlatformService.OpenAppDetailsSettingsAsync` принимает `ProfileKind`. В рабочем профиле переход использует существующий подписанный action `RequestUsageStatsAccess` с `AndroidCommandContract.ExtraOpenAppDetailsSettings`, поэтому не требует обновления cross-profile intent filters ранее созданного профиля. `DummyActivity` проверяет этот флаг до проверки самого разрешения и открывает `ACTION_APPLICATION_DETAILS_SETTINGS` для своего пакета. Возврат обрабатывается через `_pendingResumePermissionKind`, включая отложенный resume во время выполнения команды; ошибки открытия очищают ожидание и показывают ручной маршрут. Разрешение считается выданным только после повторного чтения его состояния.

Онбординг состоит из создания рабочего профиля и выдачи системных доступов, без которых отдельные функции не могут работать стабильно.

| Разрешение / доступ | Профиль | Зачем нужно |
| --- | --- | --- |
| Рабочий профиль | Личный и рабочий | Основа изоляции и управления приложениями. |
| Уведомления | Личный | Нужны foreground-сервисам и фоновой активности. |
| Установка APK | Рабочий | Нужна для копирования пользовательских приложений в рабочий профиль. |
| Usage Stats | Рабочий | Нужен монитору скрытых приложений, чтобы понять, когда приложение покинуто. |

`AndroidPermissionCoordinator` читает состояние этих доступов через `AndroidCommandCenter`: boolean-запросы рабочего профиля объединяются в `QueryPermissions`, а legacy actions `QueryUsageStatsAccess`, `QueryPackageInstallAccess` и `QueryAllFilesAccess` в `DummyActivity` также используют общий handler. Запросы, которые должны открыть системные настройки, остаются Activity-потоком, потому что соответствующие экраны должны открываться в рабочем профиле.

Флаг завершения онбординга хранится в локальном хранилище. View model периодически перепроверяет состояние профиля и разрешений, чтобы перевести пользователя на следующий шаг без ручного обновления экрана.

Одновременные проверки разрешений из dashboard и онбординга используют один выполняющийся запрос: повторный `QueryPermissions` с приоритетом `Refresh` отменил бы предыдущий в Android scheduler. На время обработки «Открыть приложения» включается busy-состояние, подавляющее автоматическое обновление при возврате из командной Activity. После сохранения завершения dashboard обновляется без повторной проверки уже прочитанных разрешений. Ошибки отображаются в самом онбординге, а недостающие разрешения возвращают пользователя к шагу их выдачи.

Запросы разрешений используют разные Android-механизмы. Уведомления запрашиваются через runtime permission `POST_NOTIFICATIONS`, Usage Stats и установка APK открываются из рабочего профиля. VPN-доступ и overlay-доступ запрашиваются не в онбординге, а как требования модуля `VPN Guard`: VPN через `VpnService.prepare()`, overlay через страницу настроек приложения, где пользователь вручную включает `SYSTEM_ALERT_WINDOW`. После возврата в приложение view model перечитывает разрешения на `OnResume`, если этот тип доступа меняется вне Agnosia.

## Локальное хранение

Настройки и состояние операций хранятся в `SharedPreferences` с именем `agnosia.preferences` и режимом `FileCreationMode.Private`. Хранилище инициализируется через `LocalStorageManager` в каждом профиле отдельно. Журнал хранится отдельно в приватном файле `agnosia-log.json`: до 100 записей, сообщения ограничены 4096 символами, запись выполняется через временный файл и атомарную замену. Старый `log_entries` переносится при чтении.

| Группа данных | Ключи / примеры | Для чего нужны |
| --- | --- | --- |
| Состояние настройки | `has_setup`, `is_setting_up`, `onboarding_completed` | Понимание, завершён ли онбординг и идёт ли создание профиля. |
| Привязка рабочего профиля | `managed_profile_user_handle`, `managed_profile_user_serial`, timestamps | Диагностика и восстановление после удаления или сбоя профиля. |
| Аутентификация команд | `auth_key` | HMAC-ключ для межпрофильных команд. |
| Настройки UI и каталога | `show_all_apps`, `app_theme`, `logging_enabled` | Поведение интерфейса, списка приложений и журнала. |
| VPN-настройки | `disable_vpn_before_work_launch`, `enable_vpn_after_work_freeze`, `vpn_after_work_freeze_client`, `tunguska_automation_token`, `have_active_vpn_session` | Автоматизация отключения и повторного запуска VPN. |
| Lockdown | `lockdown_enabled`, `lockdown_blocked_packages` | Always-on lockdown VPN и список рабочих пакетов без интернета. |
| Отправка в личный профиль | `allow_sharing_to_personal_profile`, `sharing_enabled_at` | Синхронизируемый флаг и локальное время его включения. Старое меню не даёт отсрочку после повторного включения. |
| Скрытые приложения | `hidden_app_active_session` | Снимок активной сессии, ожидающей заморозки и уведомления родительского профиля после перезапуска сервиса. |
| Повтор синхронизации | `pending.setting.*` | Значения настроек, для которых рабочий профиль ещё не подтвердил применение. |

Настройки журнала, VPN перед запуском, отправки в личный профиль, File Shuttle и Risk Engine синхронизируются в рабочий профиль через `AgnosiaActions.SynchronizePreference` с подписанным подтверждением результата. Снимок настроек и pending-значения сохраняются одной транзакцией editor вне UI-потока. Неудачная отправка оставляет pending. Повторное сохранение и обновление dashboard при доступном профиле повторяют синхронизацию, включая выключенные значения. Запоздалый ack не удаляет более новое значение. UI сообщает, когда локальное сохранение выполнено, а рабочий профиль ещё не подтвердил применение. При выключении логирования рабочий журнал очищается после доставки команды.

## Управление приложениями

Операции над приложениями проходят через `AndroidAppCommandCoordinator`. Он выбирает нужный путь в зависимости от профиля, системности приложения и доступности APK.

| Операция | Как выполняется |
| --- | --- |
| Копировать в рабочий профиль | Для пользовательских приложений передаётся APK и split APK в `PackageInstaller`; для системных вызывается `enableSystemApp`. |
| Копировать в личный профиль | Запускается package operation из рабочего профиля обратно в личный. |
| Переместить в рабочий профиль | Копирование в рабочий профиль, независимое подтверждение его состояния через `AndroidCommandCenter` или проверку рабочей клавиатуры, затем удаление из личного. |
| Скрыть / восстановить | В рабочем профиле вызывается `setApplicationHidden`. |
| Удалить | Пользовательские приложения удаляются через `PackageInstaller`. Внутренний путь для системного приложения рабочего профиля скрывает его, но кнопка удаления для системных пакетов в UI недоступна. |
| Изменить runtime-разрешения | В подробном списке разрешений рабочего приложения можно запретить, снять запрет или разово отозвать подходящее runtime-разрешение. Это доступно и для системных рабочих приложений, если Android позволяет изменить конкретное разрешение. |
| Межпрофильный доступ | `setCrossProfilePackages` задаёт список пакетов, которым администратор разрешает запросить согласие пользователя на cross-profile interaction. Это не выдаёт доступ к файлам или контактам второго профиля. См. [Android DevicePolicyManager](https://developer.android.com/reference/android/app/admin/DevicePolicyManager#setCrossProfilePackages(android.content.ComponentName,%20java.util.Set)). |

После первой установки обычного пользовательского приложения Agnosia сразу пытается скрыть рабочую копию. Под блокировкой операций `SetPackageHiddenCommandHandler` проверяет наличие установленного пакета, в том числе скрытого. Если системный установщик сообщил об успехе раньше готовности пакета, флаг `AfterInstall` разрешает до 20 повторов с интервалом 500 мс внутри той же команды. Ручное переключение обходится одной попыткой. Системное приложение включается без автоматического скрытия. Пользователь запускает скрытую копию из карточки или виджета.

При повторном копировании рабочий профиль проверяет установку, версию, видимость пакета и наличие ожидающей заморозки под общей блокировкой операций с изоляцией. Для установленного видимого пакета без ожидающей заморозки подписанный ответ содержит `ResultWorkCopyWasManuallyVisible`. Обычное копирование в этом случае пропускает скрытие. При перемещении обычного приложения `CloneForMoveAsync` сохраняет требование скрыть рабочую копию и отдельно подтвердить её состояние до удаления личной.

Пользовательские приложения копируются не через файловый менеджер, а через `PackageInstaller.Session`: Agnosia берёт `SourceDir` и `SplitSourceDirs`, пишет все части APK в install session и ждёт callback. Если Android возвращает `PendingUserAction`, `DummyActivity` открывает системный экран подтверждения и продолжает операцию после результата. Перед удалением скрытого пакета Agnosia временно снимает hidden state, иначе системный uninstall может не увидеть пакет. Признак исходного hidden-состояния передаётся через callback `PendingIntent`: отмена, ошибка старта, ошибка подтверждения и любой failure status повторно скрывают пакет, а success завершает транзакцию без rollback. Для приложений, кроме клавиатур, команда `MoveToWork` в UI является составной операцией: сначала clone в рабочий профиль, затем `QueryPackageState` через `AndroidCommandCenter` подтверждает `installed=true` и ожидаемое hidden-состояние (`true` для пользовательской и `false` для системной копии). Только после этого разрешён uninstall из личного профиля. Ошибка, несовпадение package/state или исключение сохраняют личную копию и обновляют dashboard; если уже разрешённое удаление не удалось, рабочая копия остаётся созданной, а статус сообщает о частичном успехе.

### Установка выбранного APK

`InstallWorkApkAsync` открывает системный `ACTION_OPEN_DOCUMENT` в личном профиле. Agnosia один раз читает выданный `content://`, проверяет метаданные приватной копии через `GetPackageArchiveInfo` и выдаёт временное право чтения одного файла через `SelectedApkProvider`. В подписанной команде `InstallPackage` передаются идентификатор файла, пакет, версия и срок операции. Рабочий профиль сверяет идентификатор с URI в `ClipData`. Путь к личному хранилищу и доступ ко всему хранилищу не требуются.

После подтверждения `DummyActivity` повторно проверяет состояние пакета. Перед `PackageInstaller.Session.Commit` проверка повторяется. Результат выбранного APK приходит через связанный с этой сессией `PendingIntent`. При потере Activity обработчик завершает изоляцию и возвращает подписанный ответ. Новое приложение скрывается в рабочем профиле до сообщения об успехе. Для зарегистрированной экранной клавиатуры используется штатная настройка метода ввода. В конце операции личный профиль отзывает разрешение и удаляет временный файл.

Для обновления `WorkApkTarget` хранит версию, время предыдущего обновления, состояние установки, изоляции и активного сеанса. Подтверждение показывает обе версии и предупреждает об общей версии в нескольких профилях. Система проверяет подпись при обновлении на месте. Понижение версии, обновление системного пакета и обновление во время активной сессии исключены. `SelectedApkCallback.WasHidden` отличает новую установку от обновления видимого и скрытого приложения. Agnosia не удаляет прежнюю копию и не снимает изоляцию перед передачей APK установщику.

### Клавиатура рабочего профиля

При завершении первичной настройки Agnosia один раз отправляет подписанную команду `ConfigureWorkKeyboard` через Activity. Рабочий профиль сохраняет действующую текстовую клавиатуру. При отсутствии выбора он ищет среди уже разрешённых методов личный, системный или единственный доступный. Если Android ещё формирует список методов нового профиля, Agnosia повторяет проверку до десяти раз с интервалом 200 мс. Если нужна установка, личная сторона повторно сверяет выбранный метод и вызывает обычное копирование с подтверждениями Android. Отмена оставляет профиль настроенным.

`AndroidKeyboardApi` проверяет реестр [InputMethodManager](https://developer.android.com/reference/android/view/inputmethod/InputMethodManager), экспорт службы и разрешение `BIND_INPUT_METHOD`. Достаточен хотя бы один невспомогательный подтип `keyboard`. Поддерживаются и методы без статически объявленных подтипов. Отдельная голосовая служба или один фильтр интентов не дают исключения из изоляции.

При копировании новой клавиатуры Agnosia пропускает автозаморозку. Повторное копирование сохраняет явную изоляцию и ожидающую заморозку. При снятии изоляции рабочая сторона возвращает идентификатор обнаруженной клавиатуры даже после удаления личной копии. Перед перемещением `VerifyMove` проверяет включение и доступность той же службы в рабочем профиле. После проверки рабочей копии Agnosia ещё раз сверяет активный личный метод ввода перед удалением.

Для отключённой клавиатуры открывается [экран способов ввода Android](https://developer.android.com/reference/android/provider/Settings#ACTION_INPUT_METHOD_SETTINGS) с подсказкой перейти на рабочую вкладку. Прошивка может её проигнорировать. Пока открыт этот экран, Agnosia проверяет разрешение через `EnabledInputMethodList` и после подтверждения закрывает свой запрос. При возврате результат перепроверяется даже при `RESULT_CANCELED`. Подписанный запрос действует две минуты. Владелец профиля может [назначить разрешённый метод](https://developer.android.com/reference/android/app/admin/DevicePolicyManager#setSecureSetting(android.content.ComponentName,%20java.lang.String,%20java.lang.String)) через `DEFAULT_INPUT_METHOD`. Список разрешённых методов меняет сам Android.

При штатном выключении рабочий процесс может получить [ACTION_SHUTDOWN](https://developer.android.com/reference/android/content/Intent#ACTION_SHUTDOWN). Если выбранный метод недоступен до разблокировки, Agnosia сохраняет в закрытом хранилище профиля его идентификатор, номер загрузки и идентификатор единственной разрешённой системной клавиатуры с поддержкой Direct Boot, если такая есть. После разблокировки на следующей загрузке разрешено восстановить прежний метод только при отсутствии выбора или замене именно на эту системную клавиатуру. Android не сообщает, кто сменил метод. При нескольких возможных заменах сохраняется текущий выбор. Отключённый метод не включается. При аварийной перезагрузке или остановленном процессе события выключения может не быть.

При удалении рабочего метода ввода Agnosia проверяет наличие действующего выбора. Если до запуска установщика выбор пуст, приложение может назначить уже разрешённую системную клавиатуру. После подтверждённого удаления Agnosia проверяет, что службы удалённого пакета исчезли из реестра Android, а выбранный метод присутствует в нём. Проверка выполняется до десяти раз с интервалом 150 мс. Если выбор пуст или всё ещё указывает на удалённый пакет, Agnosia пробует выбрать уже разрешённую системную клавиатуру. Отмена сохраняет пакет и возвращает прежнее состояние изоляции. Задержка обновления реестра не превращает завершённое удаление в ошибку.

## Каталог приложений

После успешного callback установки проверка `installed` включает `MatchUninstalledPackages` вместе с `MatchDisabledComponents`: это позволяет увидеть уже скрытую рабочую копию при обновлении. Обязательная проверка `ApplicationInfoFlags.Installed` исключает удалённые пакеты с сохранёнными данными. Временное снятие изоляции для этой проверки не требуется; ожидание видимости для операций, которым нужен доступ к компонентам пакета, остаётся прежним.

Dashboard применяет профиль, разрешения и модули только после успешной загрузки всего снимка. Временный сбой связи с рабочим профилем не превращается в снимок отсутствующих разрешений; сохраняются последние достоверные данные, показывается локализованная ошибка и разрешается повторная загрузка при resume. Неуспешное или отменённое чтение разрешений останавливает завершение onboarding, даже если старый снимок показывал все разрешения.

Запросы рабочих настроек разрешений доставляют подписанный ответ через explicit одноразовый mutable `PendingIntent` закрытого `ActivityCommandResultReceiver`. Это подтверждение открытия системного UI, а актуальные разрешения читаются после resume. Ответ проверяется по HMAC, сроку подписи, correlation ID, виду команды и подписанному result code. Parcelable callback исключён из HMAC, идентичность и результат команды подписаны. Callback устраняет зависимость от задержанной доставки `OnActivityResult`, пока пользователь находится в Settings или launcher. Окно проверки подписи 30 секунд не увеличивается. Основание — [Android PendingIntent](https://developer.android.com/reference/android/app/PendingIntent), [Activity result lifecycle](https://developer.android.com/reference/android/app/Activity#onActivityResult(int,int,android.content.Intent)).

Каталог строится из двух независимых запросов: личный профиль читается локально, рабочий профиль опрашивается через `AndroidCommandCenter`. В автоматическом режиме поддерживаемые запросы идут через Provider с допустимым Activity fallback; app list, одиночные и batch-иконки, logs, permissions и cross-profile packages выполняются общими command handlers. Оба результата приводятся к `AppSnapshot`, чтобы UI не зависел от Android-типов.

```text
AndroidDashboardReader.LoadAppInventoryAsync()
   ├─ QueryAppsAsync(Personal)
   │    └─ PackageManager.GetInstalledApplications(...)
   └─ QueryAppsAsync(Work)
        └─ AndroidCommandCenter → handler в целевом профиле
             ├─ Provider URI → CommandProvider
             └─ DPM intent-forwarder → signed DummyActivity
```

При чтении приложения Agnosia собирает:

| Поле | Источник |
| --- | --- |
| Название, package name, launchability | `PackageManager`: обычный launch intent и package-scoped `MAIN/INFO`/`MAIN/LAUNCHER` для hidden components. |
| Системность и installed/hidden state | `ApplicationInfo`, `DevicePolicyManager.isApplicationHidden`. |
| APK и split APK | `ApplicationInfo.SourceDir`, `SplitSourceDirs`. |
| Runtime grant state | `PackageInfo.RequestedPermissionsFlags`. |
| Foreground service types | `PackageInfo.Services`. |
| Special access | Secure settings и AppOps. |
| Иконка | Кэш `AndroidAppIconResolver`, затем очередь прогрева иконок. |
| Risk analysis | `AppPermissionRiskCatalog.Analyze(...)`. |

По умолчанию системные и служебные пакеты скрываются из каталога. Переключатель `Показывать все пакеты` включает их отображение, но иконки системных приложений всё равно не подгружаются, чтобы не тратить ресурсы на низкополезные элементы.

Иконки имеют два уровня оптимизации. Android-слой хранит PNG в памяти и в `CacheDir/app-icons`, ключ строится из хэша package name и version code. UI-слой дополнительно собирает видимые запросы в батчи с задержкой 60 ms и пропускает их через один gate, чтобы не запускать много параллельных межпрофильных команд. Если иконка ещё не прогрета, карточка сначала отображается без неё, а повторная загрузка приходит позже из кэша.

## Виджеты рабочего профиля

В личном профиле `AppsWidgetProvider`, `SingleAppWidgetProvider` и `FreezeAllWidgetProvider` используют общий `AppWidgetCatalog`. Серийный номер рабочего профиля связывает снимок каталога, кэш иконок и действия виджетов. В отдельных `SharedPreferences` с именем `agnosia_apps_widget` хранятся снимок `catalog`, настройки `settings_{id}` и индекс первого видимого приложения `start_{id}`. В `CacheDir/widget-icons` ключ PNG учитывает также пакет и версию. При смене профиля каталог сбрасывается.

Для двух ориентаций экрана `WidgetRenderer` передаёт лаунчеру парные `RemoteViews`. Они используют одну позицию и общий набор декодированных иконок. Индекс перехода входит в URI кнопки «Далее», поэтому разные раскладки и страницы получают независимые действия.

`LauncherPackageChanges` удерживает один `LauncherApps.Callback` на время жизни процесса. При пересоздании экрана меняются только подписчики C#. После выгрузки процесса первое взаимодействие с виджетом повторно сверяет каталог через Provider.

`CommandProfileAvailabilityReceiver` слушает системные события рабочего профиля. Android может отложить `MANAGED_PROFILE_UNAVAILABLE` у фонового процесса, поэтому при `PROFILE_INACCESSIBLE` получатель сверяет серийный номер профиля и перерисовывает виджеты из кэша. Пауза сбрасывает время последней сверки. При возобновлении и разблокировке близкие по времени запросы каталога объединяются. Выгруженный процесс не получает эти события. Состояние профиля проверяется при создании `MainActivity`, обращении к виджету и плановом обновлении Android.

`WidgetProfileReads` прерывает чтение каталога, статусов и иконок при остановке или замене профиля. Данные из интерфейса Agnosia принимаются только для того профиля, в котором начался запрос. `WidgetPackageObserver` объединяет поступившие события установки и удаления за 200 мс. Приватный `AppsWidgetProvider` выполняет обновление в пределах `GoAsync`. Новые события во время обновления накапливаются для следующего прохода. Если Android отложил доставку событий `LauncherApps`, при перелистывании после простоя виджет повторно запрашивает каталог через Provider.

Команда `QueryWidgetApps` возвращает пользовательские приложения с точкой запуска, их версии и состояние изоляции. Она не запускает анализ разрешений. Рабочий процесс отдаёт по 40 записей из одного снимка. Запросы из фона используют только Provider. Редактор на переднем плане также поддерживает Activity. Неполный список не удаляет сохранённый выбор. Иконки видимых ячеек запрашиваются отдельно при отсутствии в кэше.

В режиме Activity виджет получает список из Agnosia. Для видимых значков он проверяет версию APK в личном профиле, а для приложений только в рабочем профиле использует `LauncherApps` с серийным номером настроенного профиля и сверяет версию APK. Это не открывает окно рабочего профиля в фоне. Поздний ответ со значком из интерфейса принимается только при совпадении профиля, имени пакета и версии.

Подтверждения заморозки привязаны к идентификатору запуска. При неудачной попытке скрытия отдельный сигнал обновляет значок и не подтверждает восстановление VPN.

Команда `FreezeIsolatedApps` не принимает список пакетов. Под общей блокировкой операций рабочий профиль получает сеансы из хранилища монитора и подтверждает заморозку по каждому пакету. Временная видимость для изменения системной политики остаётся в ведении своего механизма восстановления. Если исход команды неизвестен, транспорт не повторяет её через Activity.

## Запуск из виджета

Закрытая `WidgetLaunchActivity` получает неизменяемый `PendingIntent` с идентификатором виджета, серийным номером профиля и именем пакета. Перед запуском проверяются текущий профиль и принадлежность пакета выбранному виджету. При ошибке заморозки открывается карточка приложения.

Виджет вызывает `AndroidAppCommandCoordinator.LaunchAsync`, как и карточка Agnosia. Команда проверяет изоляцию и VPN Guard, передаёт подписанный запрос рабочему профилю и использует монитор сессии для повторного скрытия приложения.

## Автоматическая заморозка

Перед запуском из карточки или виджета Agnosia запрашивает состояние пользовательского приложения у рабочего профиля через `QueryPackageState`. Скрытый пакет и временно видимый пакет с активной сессией или отложенным скрытием считаются изолированными. Только для них выполняются проверки VPN Guard и запускается `HiddenAppSessionMonitorService`. Видимый пакет без ожидающего скрытия открывается без управления VPN и автозаморозки.

Рабочий профиль повторно проверяет режим из подписанной команды под блокировкой операций. Если за время запуска изоляция изменилась, команда завершается с предложением повторить запуск. При недоступном состоянии запуск отменяется. Решение о времени автоматического скрытия принимает `HiddenAppSessionMonitorStateMachine`.

В рабочем профиле закрытая для внешнего запуска `ProxyActivity` сначала проверяет видимость пакета и наличие отложенной заморозки. Для изолированных приложений она проверяет доступ к истории использования до изменения видимости пакета. Если подтвердить доступ не удаётся, Agnosia отменяет запуск и предлагает включить разрешение в рабочем профиле. Для прямого запуска без изоляции этот доступ не требуется.

```text
WaitingForTargetForeground
        │
        │ target foreground или системный делегированный экран
        ▼
TargetForegroundOrDelegated
        │
        │ приложение ушло в фон и это подтверждено
        ▼
InactiveCandidate
        │
        │ прошло 10 секунд без возврата целевого приложения на передний план
        ▼
Completed → setApplicationHidden(..., true)
```

Свежий STOPPED/DESTROYED целевой Activity с timestamp не раньше начала текущей сессии может перевести WaitingForTargetForeground прямо в InactiveCandidate, даже если RESUMED пропущен. HiddenAppUsageObservationReducer учитывает порядок timestamp, повторную доставку, остановку старой Activity и системные переходы; отсутствие событий или разрешения не создаёт доказательство сворачивания. Подтверждение попытки StartActivity не выставляет фиктивный foreground.

Публичный [UsageEvents.Event](https://developer.android.com/reference/android/app/usage/UsageEvents.Event) сообщает имя пакета и класс Activity. Два экземпляра одного класса выглядят одинаково. Если после паузы первого экземпляра второй успел открыться до остановки первого, монитор сохраняет состояние нового окна и игнорирует запоздавшую остановку прежнего. Если в первые 3 секунды поверх нового окна появился диалог и пришёл `STOPPED`, монитор относит его и последующий `DESTROYED` к предыдущему экземпляру. Следующая остановка учитывается отдельно. Это эвристика, идентификаторы экземпляров из `dumpsys` приложению недоступны.

Монитор распознаёт прямой переход в системный Google Play (`com.android.vending`), когда магазин открывается в течение 3 секунд после паузы исходного окна, до его остановки и без промежуточного приложения. Статус системного пакета проверяется через PackageManager. Проверка также нужна для диалогов производителя, распознаваемых по имени класса. Переходы между экранами магазина и возврат из системного входа сохраняют сеанс. Обычные сторонние приложения такого исключения не получают.

При нажатии «Домой» рабочий профиль может не увидеть запуск личного лаунчера. Если исходное окно уже остановлено, отсчёт начинается при завершении связанного системного окна. Если пользователь успел вернуться и снова свернуть приложение между двумя запросами, `LastActiveAt` позволяет начать новый отсчёт. Повторное событие уничтожения без возврата оставляет прежний срок.

В Debug-сборке первые две минуты ожидания foreground контрольный запрос от начала сессии минус две секунды выполняется не чаще раза в пять секунд. Он логирует user/session/launch ID, границы запросов и до 32 последних событий целевого пакета с признаком присутствия в обычном запросе. Контрольный запрос не меняет cursor и результат наблюдения. Потеря событий из-за cursor пока не подтверждена; изменение окна запросов не выдаётся за доказанное исправление.

Сервис не прячет приложение по одному слабому признаку. Он использует только доступные приложению документированные сигналы:

| Источник | Что даёт |
| --- | --- |
| `UsageStatsManager.queryEvents()` | `ACTIVITY_RESUMED` подтверждает активность; только `ACTIVITY_STOPPED`/`ACTIVITY_DESTROYED` подтверждают невидимость. `ACTIVITY_PAUSED` не завершает сессию, потому что Activity может оставаться видимой в multi-window. |
| `PowerManager.IsInteractive` | Немедленную заморозку при неактивном экране. |
| Список системных экранов | Settings, PermissionController, PackageInstaller, DocumentsUI и похожие делегированные flows не завершают сессию. |

`ActivityManager.AppTasks`, proxy `TaskId` и `OnTaskRemoved()` Agnosia не используются как наблюдение: Android возвращает `AppTasks` только вызывающего приложения, тогда как target работает под другим UID и в другом task. Выход из delegated flow начинает скрытие только после ранее подтверждённого `STOPPED`/`DESTROYED`; одного `PAUSED` недостаточно. Если Usage Access отозван уже во время сессии, monitor не скрывает пакет по неподтверждённому таймауту, а сохраняет active-сессию до screen-lock safety net или явной заморозки.

Тайминги монитора:

| Параметр | Значение | Назначение |
| --- | ---: | --- |
| Fast poll | 500 ms | Стартовое окно и кандидат на неактивность. |
| Steady poll | 1500 ms | Приложение видно или идёт системный делегированный flow. |
| Idle poll | 3 s | Целевое приложение ещё не было замечено. |
| Initial launch grace | 45 s | Ожидание первого foreground-сигнала без преждевременного скрытия. |
| Post-launch transient UI grace | 45 s | Запас для системных экранов после запуска. |
| User background hide delay | 10 s | Задержка перед скрытием после подтверждённого ухода пользователя. |
| Share freeze delay | До 60 s | Отсрочка от первого распознанного открытия системного меню при включённой отправке в личный профиль. |
| Initial fast polling window | 10 s | Более частое наблюдение сразу после старта. |

Монитор ищет прямой переход от активного пакета через `ACTIVITY_PAUSED` к системной `ChooserActivity` в течение 3 секунд. Для `com.android.intentresolver` проверяется системный статус пакета. [UsageEvents](https://developer.android.com/reference/android/app/usage/UsageEvents.Event#ACTIVITY_RESUMED) показывает пакет и класс экрана. Вложенное действие, выбранный профиль, получатель и ход чтения монитору неизвестны. Поэтому возможна отсрочка для других применений [`ACTION_CHOOSER`](https://developer.android.com/reference/android/content/Intent#ACTION_CHOOSER), а при нестандартном меню остаются обычные правила.

`ShareFreezeDelay` вычитает задержку наблюдения из минуты и сохраняет срок по [`elapsedRealtime()`](https://developer.android.com/reference/android/os/SystemClock#elapsedRealtime()) в активной сессии. Повторы событий и перезапуск службы сохраняют срок. В уведомлении рабочей копии используется системный обратный отсчёт. При возврате к источнику, отключении опции или остановке профиля отсрочка снимается. На границе минуты монитор повторно проверяет видимость и уже прошедшее время в фоне. Блокировка, ручная заморозка, снятие изоляции и замена сессии сохраняют приоритет. Порядок восстановления VPN не меняется.

При завершении monitor сначала переводит active-сессию в durable pending-hide и только затем вызывает device policy. Отказ DPM оставляет hide-обязательство в snapshot с exponential backoff 1/2/4/8/16/30 секунд. После подтверждённого `IsApplicationHidden == true` рабочий профиль отправляет переданный при запуске подписанный `PendingIntent` личного профиля. Пока существует active-сессия или hide-очередь, foreground service остаётся активным. Причина `session_replaced` не создаёт callback: VPN ownership уже передан новой сессии.

Если пользователь отключает изоляцию вручную, Agnosia запрашивает видимость пакета без промежуточной заморозки. После подтверждения Android она завершает сессию, отменяет отложенное скрытие этого пакета и сохраняет уведомление для восстановления VPN. При потере ответа команда считается успешной, только если рабочий профиль подтвердил, что пакет установлен, видим и больше не ожидает скрытия.

При блокировке экрана `WorkProfileLockFreezeService` и `LockFreezeCleanupJobService` переводят сохранённую active-сессию в ту же pending-hide очередь и пытаются скрыть все записи. Safety net явно запускает foreground retry service для любой оставшейся hide-записи.

При резервировании запуска сохраняется `Settings.Global.BootCount`. После перезагрузки задача завершает сеансы прошлых загрузок даже при включённом экране. Перед скрытием она повторно проверяет состояние под блокировкой операций. Если пользователь уже запустил приложение заново или снял изоляцию, запоздавшая задача его не скроет. Для старых записей без номера загрузки и при недоступном счётчике сохраняется обычное поведение при блокировке экрана.

На Android 14+ после изменения видимости пакета Agnosia просит PackageManager сразу записать ограничения рабочего профиля. В [AOSP 16](https://android.googlesource.com/platform/frameworks/base/+/android16-release/services/core/java/com/android/server/pm/PackageManagerService.java#6034) штатная запись отложена. Если перезагрузка прервёт её, сохранённая видимость может расходиться с политикой DevicePolicyManager ещё до запуска приложений.

Для записи Agnosia переключает собственный закрытый приёмник без фильтров между `Default` и `Disabled`. В манифесте он выключен, поэтому оба состояния оставляют его выключенным. Смена состояния с [`SYNCHRONOUS`](https://developer.android.com/reference/android/content/pm/PackageManager#SYNCHRONOUS) и `DONT_KILL_APP` выполняется вне главного потока. Запуск через Agnosia, команды переключателя и монитор дожидаются попытки записи. Если система отклонила запрос, остаётся стандартная отложенная запись Android. Отказ не отменяет уже подтверждённую смену видимости и не прерывает наблюдение за приложением.

При обновлении Agnosia Android останавливает прежний процесс монитора. Получив `MY_PACKAGE_REPLACED`, рабочая копия возобновляет наблюдение за активным сеансом и отложенными скрытиями текущей загрузки. Приложение на переднем плане остаётся открытым до обычного условия заморозки. Если остались только уведомления для личного профиля, монитор не запускается.

После паузы рабочего профиля Android может отправить рабочей копии `BOOT_COMPLETED` без изменения номера загрузки устройства. Agnosia возобновляет наблюдение за сохранённым сеансом и проверяет [причину последнего завершения своего процесса](https://developer.android.com/reference/android/app/ApplicationExitInfo#REASON_USER_STOPPED). Если Android подтвердил остановку профиля после начала сеанса, монитор ждёт 10 секунд с первого успешного чтения Usage Stats после восстановления. Он проверяет события с момента остановки в пределах последних 10 минут, чтобы учесть запоздалые данные. Появление приложения на переднем плане отменяет отсчёт. Новый запуск через Agnosia получает отдельный сеанс.

До unhide рабочий профиль сохраняет reservation с идентификатором сессии и передаёт исходный immutable callback в системный alarm. Android удерживает вложенный `PendingIntent` после завершения процесса. После подтверждённого скрытия запись переходит в outbox; успешный `Send()` её не удаляет. Личный receiver проверяет HMAC, сохраняет `RestoreReady` и планирует повтор восстановления; только затем возвращает подтверждение через ordered callback `IOnFinished`. После такого подтверждения рабочий outbox удаляется. Alarm повторяется до подтверждения либо замены сессии; ошибки и завершение процесса до подтверждения сохраняют повтор. Во время активной рабочей сессии alarm проверяет состояние через receiver, без открытия Activity.

Запуск, повторное скрытие, проверка состояния пакета и временная видимость при отзыве разрешений используют общий async gate. Snapshot сохраняется через `Commit` до unhide; изменения после ожиданий применяются к актуальной записи по session ID. Reservation сохраняет предыдущую сессию для возврата при неудаче запуска. Screen-lock receiver не блокирует UI на занятом gate: он сохраняет pending-hide и передаёт выполнение сервису. Отзыв разрешений выполняет cleanup в `finally`, без отменённого токена; отказ скрытия оставляет durable retry и возвращает ошибку вместо успеха.

## VPN-сценарии

VPN-логика решает две отдельные задачи:

1. Перед запуском рабочего приложения временно убрать активный VPN из личного профиля.
2. Если до запуска работал личный VPN и пользователь разрешил восстановление, после заморозки отправить команду выбранному клиенту.

Модуль управляется флагом `disable_vpn_before_work_launch`. Личная настройка `vpn_auto_restore_enabled` по умолчанию включена. Старая пара выключенных флагов означала выключенный модуль. При миграции режим без восстановления сохраняется, если раньше был включён только первый флаг. Переключатель сохраняется отдельно от очереди общих настроек. Выключение отменяет текущее обязательство, включая повтор, откат и восстановление после перезагрузки. Проверка разрешения и отправка команды сериализованы с записью настройки. В режиме ручного включения VPN запуск из карточки и виджета пропускают проверку клиента, создание обязательства и показ окна.

### Временное отключение VPN

Пассивное чтение разрешений использует `AndroidPermissionApi.HasVpnControlPermission`: AppOps `android:activate_vpn` для собственного UID и пакета, без сохранённого флага. На API 31–35 вызывается `UnsafeCheckOpNoThrow`, на API 36+ — `CheckOpNoThrow`; подтверждённым считается только `Allowed`, недоступная проверка возвращает false. `VpnService.Prepare` разрешён только в явном запросе управления VPN и сценариях запуска/отключения: вызов при refresh может отозвать активный VPN другого приложения. Основания: [VpnService.prepare](https://developer.android.com/reference/android/net/VpnService#prepare(android.content.Context)), [AppOpsManager](https://developer.android.com/reference/android/app/AppOpsManager), [операция VPN в AOSP Android 15](https://raw.githubusercontent.com/aosp-mirror/platform_frameworks_base/android-15.0.0_r1/core/java/android/app/AppOpsManager.java).

`TransientVpnDisconnectService` - короткоживущий `VpnService`. Если Android уже выдал Agnosia право управлять VPN, сервис создаёт минимальный VPN-интерфейс и сразу закрывает его. Android переключает активный VPN на Agnosia, прежний VPN-клиент теряет активное соединение, после закрытия интерфейса VPN остаётся выключенным.

```text
Проверить work profile / quiet mode / cross-profile target / VPN restore handler
   │
   ├─ preflight failure → не трогать VPN, вернуть ошибку
   │
   └─ preflight success
        ▼
      Проверить активный VPN
        │
        ├─ VPN нет → запускать рабочее приложение
        │
        └─ VPN есть
             ▼
           при автоматическом восстановлении сохранить обязательство rollback
             ▼
           VpnService.prepare()
             ▼
           transient interface 10.73.0.1/32, MTU 1280
             ▼ 350 ms
           закрыть interface
             ▼ 120 ms
           запуск с ожиданием отдельного acknowledgement
             │
             ├─ попытка подтверждена → commit до WorkAppFrozen
             ├─ доказанный отказ → rollback собственного VPN-обязательства
             └─ timeout/cancel после отправки → сверить launchId и hidden, сохранить owner до подтверждения
```

Обязательство вернуть VPN хранится как versioned durable ownership-запись с `launchId` и package name. Координатор сериализует запуск из UI и виджета и callback одним process-wide async gate. Обязательство записывается до `VpnService.prepare()`, потому что уже выдача права другому VPN-приложению может деактивировать прежнее соединение. Прежний `have_active_vpn_session=true` при первом чтении мигрирует в новый формат.

При повторном hidden-launch, пока VPN уже отключён Agnosia, новая сессия наследует restore obligation без повторного takeover. После подтверждённого запуска она заменяет прежнего owner; при failure/cancellation/exception прежний owner сохраняется и VPN не восстанавливается поверх ещё активной hidden-сессии.

Отключение VPN встроено в команду `LaunchAsync` из карточки и виджета. Оба пути проверяют существование managed profile, quiet mode и доступность explicit DPM target Agnosia. Перед отключением активного VPN с автоматическим восстановлением дополнительно проверяются разрешение на показ поверх окон, доступность Activity/receiver выбранного VPN-клиента, exported/enabled и требуемое разрешение. Для Tunguska нужен automation token. Если Android требует подтверждение `VpnService.prepare()`, пользователь видит системный экран. Если после transient VPN активный VPN всё ещё обнаруживается, запуск рабочего приложения прерывается, потому что сторонний клиент мог сразу подключиться обратно.

Карточка и виджет регистрируют ожидание до отправки команды. Отдельный explicit одноразовый mutable PendingIntent адресован закрытому WorkLaunchAcknowledgedReceiver личной копии; package и launchId зафиксированы создателем, рабочая копия добавляет результат попытки StartActivity. Callback создаётся также для системного приложения и при выключенном VPN Guard. Он не зависит от OnActivityResult; последний остаётся для системных UI и query-команд. Parcelable callback исключён из HMAC по тому же правилу, что callback заморозки; launchId подписывается. Основание выбора flags: [Android PendingIntent](https://developer.android.com/reference/android/app/PendingIntent).

При первом отключении личного VPN с автовосстановлением Agnosia сохраняет `RestoreRequired` и назначает системный повтор до передачи управления Android. Если назначить повтор не удалось, Agnosia прерывает запуск до отключения VPN и убирает незавершённую запись. При переходе от одного рабочего приложения к другому прежний владелец сохраняется до отправки следующего запуска. Если личный процесс завершится во время подготовки, подтверждение предыдущей заморозки по-прежнему будет принято.

`WorkLaunchUnconfirmedException` отличает потерю подтверждения или отмену после отправки от подтверждённого отказа. Перед отправкой Agnosia сохраняет `PendingLaunchDispatched`. При потере ответа она сверяет пакет и `launchId` с рабочим профилем. Одна лишь видимость пакета не подтверждает отправленный запуск. Если профиль недоступен, запись сохраняется для повтора. Подтверждение запуска отменяет повтор. Запоздалый сигнал координатор проверяет под той же блокировкой, что и смену владельца. Если запуск уже подтверждён, сигнал игнорируется. `VpnRestoreRecoveryActivity` использует прозрачную тему и собственный host для запроса после перезапуска личного процесса. Подтверждение завершения ожидающего запуска может сразу установить `RestoreReady`. При неудаче восстановления сохраняются владелец и следующий повтор. Agnosia скрывает окно после успешного восстановления.

### Восстановление VPN

`WorkAppFrozenReceiver` подтверждает сохранённое принятие callback, а системный alarm запускает `VpnRestoreRecoveryActivity` для автоматизации VPN из активной Activity. Следующая попытка планируется до обращения к VPN-клиенту, поэтому прерывание процесса не теряет обязательство. Неудача сохраняет owner и overlay; успех очищает owner и отменяет alarm. Повторный callback уже завершённого или заменённого owner подтверждается без повторной автоматизации. Ошибка доставки work-ack после успешного восстановления не вызывает повторный toggle VPN.

`PendingOwner` восстанавливается перед следующим запуском и при возврате в главный экран: подписанный `QueryPackageState` возвращает installed/hidden и durable launch ID под тем же gate, что unhide/start/hide. Видимая подтверждённая сессия сохраняет ownership, скрытая завершает восстановление, незапущенная транзакция отменяется. После перезагрузки устройства alarm восстанавливается из personal snapshot; запоздалый boot-retry проверяет исходного owner и не затрагивает новый запуск. При недоступном рабочем профиле состояние сохраняется до следующей проверки. Force-stop и ограничения alarm на конкретной прошивке требуют испытаний на устройстве; MainActivity выполняет дополнительную сверку после открытия приложения.

Задержки alarm являются запросом к системе, а не гарантией времени доставки. Отправка команды клиенту ещё не завершает восстановление: до 10 секунд проверяется наличие внешнего VPN с интервалом 500 мс. Собственные сети Agnosia и одиночная видимая сеть при включённом Lockdown не подтверждают восстановление. Если VPN не обнаружен, obligation и штатные повторы сохраняются; наблюдение транспорта не проверяет доступность интернета через туннель. Механизм ordered acknowledgement основан на передаче `IOnFinished` при отправке broadcast PendingIntent ([реализация AOSP](https://raw.githubusercontent.com/aosp-mirror/platform_frameworks_base/master/services/core/java/com/android/server/am/PendingIntentRecord.java)).

Поддерживаемые клиенты автоматизации:

| Клиент | Механизм запуска |
| --- | --- |
| FlClash | Package/Activity/action: com.follow.clash / com.follow.clash.TempActivity / com.follow.clash.action.START. |
| Clash Meta for Android | Explicit Activity command. |
| Happ | Toggle broadcast. |
| Tunguska | Activity command с automation token. |
| WG Tunnel | Явный broadcast `com.zaneschepke.wireguardautotunnel.START_TUNNEL` на `com.zaneschepke.wireguardautotunnel.core.broadcast.RemoteControlReceiver` стабильной версии. Обязательный `key` и необязательный `tunnelName` остаются в личном профиле. Без ключа проверка до отключения VPN завершается ошибкой. |
| Throne | Явная Activity `com.nb4a.throne/io.nekohasekai.sagernet.ui.QuickEnableShortcut` с `ACTION_MAIN` для [включения выбранного профиля](https://throneproj.github.io/android/widgets/#automation). |
| RawlineMobile | Явная Activity `app.rawline.mobile/app.rawline.mobile.ui.QuickEnableShortcut` с `ACTION_MAIN`. Клиент [сам запрашивает доверие к действию](https://github.com/ttrroyy/RawlineMobile/blob/rawline-1.2.6/app/src/main/java/io/nekohasekai/sagernet/utils/ShortcutAuthorization.kt#L48-L66). Перед отправкой команды Agnosia сохраняет идентификатор запуска. Если Android принял команду, повторные попытки в том же сеансе только проверяют наличие VPN. |
| INCY | Start broadcast. |
| Exclave | Quick toggle Activity. |
| husi | Quick toggle Activity. |
| NekoBox+ | Quick toggle Activity, поддерживаются `com.nb4a.plus` и `moe.nb4a`. |
| v2rayNG | Explicit Tasker start broadcast для `com.v2ray.ang` и `com.v2ray.ang.fdroid`; один пункт UI, приоритет обычной версии. |
| olcng | Explicit Tasker start broadcast для `xyz.zarazaex.olc` и `xyz.zarazaex.olc.fdroid`; один пункт UI, приоритет обычной версии. |
| v2RayTun | Explicit Tasker start broadcast для `com.v2raytun.android`. |
| L×Box | Explicit broadcast `com.leadaxe.lxbox.START_VPN` на `com.leadaxe.lxbox.vpn.LxBoxIntentReceiver`; приёмник отключён по умолчанию и включается в настройках автоматизации. Обычная и F-Droid сборки используют `com.leadaxe.lxbox`. |
| Karing | Explicit broadcast `com.nebula.karing.action.CONNECT` на `com.nebula.karing.AutomationCommandReceiver`; в Karing может действовать список разрешённых отправителей. |

Tasker-команда использует action `com.twofortyfouram.locale.intent.action.FIRE_SETTING`, явный `TaskerReceiver` и bundle `com.twofortyfouram.locale.intent.extra.BUNDLE` с `tasker_extra_bundle_switch=true` и `tasker_extra_bundle_guid=Default`. Для v2RayTun доступность приёмника и ключей проверена по APK 5.25.81; фактическое восстановление после VPN takeover требует проверки на устройстве.

Если VPN уже активен, Agnosia не отправляет повторную команду. Для toggle-only клиентов UI показывает предупреждение, потому что такой вызов может не только включить, но и выключить VPN.

## Overlay-индикатор

`OverlayVpnService` умеет рисовать небольшой полупрозрачный квадрат 24 dp в правом верхнем углу экрана. Он задуман как технический индикатор VPN-сценария и работает только при выданном доступе `SYSTEM_ALERT_WINDOW`.

Сервис не принимает ввод, не забирает фокус и показывается после успешного временного отключения VPN перед запуском рабочего приложения. Overlay скрывается после успешного восстановления для текущего owner; при ошибке остаётся до повтора. Отсутствие overlay-доступа не блокирует остальные действия.

В этом сценарии `WorkAppFrozen` означает callback, прошедший проверку current owner: устаревший callback не скрывает overlay.

## Lockdown

Lockdown блокирует интернет выбранным приложениям рабочего профиля. Включение модуля выполняется через cross-profile команду в рабочий профиль, где Agnosia является profile owner. Рабочий агент вызывает `DevicePolicyManager.setAlwaysOnVpnPackage(admin, packageName, lockdownEnabled: true, lockdownAllowlist)` и держит `LockdownVpnService` как always-on VPN.

Список заблокированных пакетов хранится в рабочем профиле в `lockdown_blocked_packages`. При изменении списка `DummyActivity` обновляет storage, сбрасывает кэш инвентаря и просит `LockdownVpnController` пересобрать DPM-политику. Контроллер строит `directNetworkAllowlist`: все видимые установленные пользовательские приложения рабочего профиля, кроме заблокированных. Этот список передаётся в `DevicePolicyManager` как lockdown allowlist.

`LockdownVpnService` создаёт минимальный VPN-интерфейс с default routes и добавляет `directNetworkAllowlist` в `VpnService.Builder.addDisallowedApplication(...)`. Это намеренно инвертированная схема: незаблокированные приложения исключаются из технического VPN и идут напрямую через системную сеть, а заблокированные остаются внутри VPN без packet-forwarding слоя и не получают интернет. `addDisallowedApplication()` само по себе не блокирует сеть; блокировку даёт сочетание always-on VPN, lockdown и отсутствия проксирования для приложений, оставшихся внутри VPN.

Скрытые приложения не добавляются в DPM lockdown allowlist: Android может считать такой пакет несуществующим и отклонить `setAlwaysOnVpnPackage` с `NameNotFoundException`. Поэтому `ProxyActivity` после `setApplicationHidden(false)` ждёт, пока пакет снова станет видимым для `PackageManager`, затем обновляет Lockdown-политику перед `StartActivity`. Системные приложения не показываются как управляемые Lockdown-цели.

`LockdownVpnService` сейчас является минимальным always-on VPN endpoint для DPC-политики и списка `disallowedApplication`. Он не содержит полноценный userspace TCP/IP forwarder или tun2socks-движок. Если понадобится режим, где разрешённый трафик должен идти через внешний VPN/прокси вместо прямой системной сети, к этому сервису нужно добавить отдельный packet-forwarding слой и пересмотреть allowlist-схему.

## Android-компоненты

Android-проект остаётся тонким entry point, но содержит компоненты, без которых profile owner-сценарий не работает.

| Компонент | Роль |
| --- | --- |
| `MainActivity` | Запускает Avalonia UI в личном профиле. В рабочем профиле применяет политики и закрывается без основного UI. |
| `DummyActivity` | Принимает подписанные межпрофильные команды и выполняет операции внутри целевого профиля. |
| `CommandProvider` | Выполняет поддерживаемые неинтерактивные команды в рабочем профиле через URI после проверки вызывающей стороны и подписи. |
| `ProxyActivity` | Запускает временно показанное рабочее приложение и стартует монитор скрытой сессии. |
| `AgnosiaCrossProfileDocumentsProvider` и `AgnosiaFileShuttleService` | Публикуют SAF-root второго профиля и обслуживают файловые операции в его собственном хранилище. |
| `AgnosiaDeviceAdminReceiver` | Административный receiver для profile owner-политик. |
| `ManagedProfileProvisionedReceiver` | Обрабатывает завершение создания managed profile. |
| `WorkAppFrozenReceiver` | Принимает подписанный immutable `PendingIntent` после подтверждённой заморозки приложения и завершает личную часть hidden-сессии. |
| `WorkLaunchAcknowledgedReceiver` и `ActivityCommandResultReceiver` | Принимают проверяемые подтверждения запуска рабочего приложения и открытия системных экранов. |
| `PackageInstallerCallbackReceiver` | Получает результат установки или удаления APK. |
| `LockFreezeStartupReceiver` | Запускает cleanup после загрузки устройства. |
| `HiddenAppSessionMonitorService` | Foreground-сервис мониторинга скрытого приложения. |
| `WorkProfileLockFreezeService` | Следит за блокировкой экрана и завершает активную скрытую сессию. |
| `LockFreezeCleanupJobService` | Safety net для подчищения зависших сессий. |
| `OverlayVpnService` | Реализует показ overlay-индикатора после временного отключения VPN и скрытие после callback в `WorkAppFrozenReceiver`. |
| `TransientVpnDisconnectService` | Коротко занимает VPN-слот, чтобы отключить активный сторонний VPN. |
| `LockdownVpnService` | Always-on VPN endpoint для Lockdown; исключает незаблокированные рабочие пакеты из технического VPN. |

## Manifest и системные требования

Манифест фиксирует, что приложение рассчитано на устройства с device admin и managed users. Без этих возможностей Agnosia не может создать рабочий профиль и управлять пакетами внутри него.

| Manifest entry | Зачем нужен |
| --- | --- |
| `android.software.device_admin` | Требуется для profile owner и device policy API. |
| `android.software.managed_users` | Требуется для рабочих профилей. |
| `com.agnosia.app.permission.CROSS_PROFILE_COMMAND` | Signature-permission для профильной команды через `DummyActivity`. |
| `ACCESS_NETWORK_STATE` | Проверка активного VPN через `ConnectivityManager`. |
| `FOREGROUND_SERVICE`, `FOREGROUND_SERVICE_DATA_SYNC`, `FOREGROUND_SERVICE_SPECIAL_USE`, `FOREGROUND_SERVICE_SYSTEM_EXEMPTED` | Foreground-сервисы монитора, File Shuttle и VPN-сценариев. |
| `PACKAGE_USAGE_STATS` | Наблюдение за активностью скрытого приложения. |
| `QUERY_ALL_PACKAGES` | Каталог приложений, включая скрытые пакеты и пакеты без launcher Activity. |
| `MANAGE_EXTERNAL_STORAGE` | Чтение файлов своего профиля для File Shuttle после отдельной выдачи доступа пользователем. |
| `RECEIVE_BOOT_COMPLETED` | Startup cleanup после перезагрузки. |
| `REQUEST_INSTALL_PACKAGES`, `REQUEST_DELETE_PACKAGES` | Установка и удаление APK в профильных сценариях. |
| `POST_NOTIFICATIONS` | Уведомления foreground-сервисов на Android 13+. |
| `SYSTEM_ALERT_WINDOW` | Overlay-индикатор. |
| `queries` для VPN-клиентов | Позволяет Android видеть поддерживаемые пакеты автоматизации VPN. |

Android-проект собирается как APK с `ApplicationId` `com.agnosia.app`. Debug-сборка отключает стандартный Android debugger server, потому что приложение работает сразу в двух профилях, а транспорт отладки использует фиксированный localhost-порт.

Часть компонентов объявлена не в XML, а через Android attributes в C#-классах. Поэтому итоговый manifest формируется из `Properties/AndroidManifest.xml` и атрибутов `[Activity]`, `[Service]`, `[BroadcastReceiver]`, `[IntentFilter]`. Launcher вынесен в `activity-alias` `com.agnosia.app.LauncherActivity`, а в рабочем профиле этот alias отключается, чтобы пользователь не запускал второй экземпляр UI из work launcher.

## Анализ рисков разрешений

`AppPermissionRiskCatalog` оценивает отдельные чувствительные доступы и комбинации признаков. Сейчас в каталоге **26 critical-правил** и **84 dangerous-правила**. Уровень правила не означает автоматического повышения общего риска: итог зависит от группированного score.

Входные данные `AppPermissionRiskInput`:

| Категория | Примеры |
| --- | --- |
| Manifest permissions | `CAMERA`, `RECORD_AUDIO`, `ACCESS_FINE_LOCATION`, `INTERNET`, `QUERY_ALL_PACKAGES`. |
| Runtime grant state | Какие чувствительные runtime-разрешения выданы или отклонены. |
| Foreground service types | `camera`, `microphone`, `location`, `mediaProjection`. |
| Special access | Accessibility, Notification Listener, Overlay, Usage Stats, полный доступ к файлам, выбранная клавиатура, автозаполнение, активный администратор. Недоступное чтение сохраняется как unknown. |
| AppOps | Исходные режимы для заявленных разрешений, которым Android сопоставляет операцию через PermissionToOp; MODE_FOREGROUND сохраняется отдельно. AppOps не заменяет runtime grant. |
| SDK | Версия устройства и target SDK приложения. |
| Observed signals | Выбранные SMS/dialer/assistant-роли. Активный MediaProjection, VPN control и assistant screen content модель принимает только при явном подтверждении; обычный сборщик чужих пакетов его не имеет. |

Оценка строится из группированных правил: если несколько правил относятся к одной группе, в итог идёт сильнейшее из них. Это снижает эффект двойного счёта для похожих признаков. Доступ к записям здоровья и показания датчиков тела считаются разными возможностями и входят в разные группы.

| Компонент score | Что отражает |
| --- | --- |
| Data Sensitivity | Чувствительность данных: геолокация, микрофон, камера, SMS, файлы. |
| Persistence | Способность жить в фоне: boot receiver, foreground service, exact alarm. |
| Exfiltration | Эффективные каналы: интернет, локальная сеть с Android 17, Bluetooth Connect, NFC, SMS, поддерживаемая запись файлов. Берётся максимальная сила канала (1–2), каналы не суммируются. Bluetooth scan, Wi-Fi discovery и ranging не считаются передачей данных. |
| Control Surface | Управляющие поверхности: Accessibility, Overlay, Usage Stats, VPN. |
| Stealth | Запрос обхода энергосбережения. |
| Legitimacy Penalty | Снижение риска, если runtime-разрешение отклонено или AppOps блокирует доступ. |
| Confidence | Отдельная оценка достоверности: подтверждены ли чувствительные признаки, относящиеся к совпавшим правилам. Баллы риска не добавляет. |

Итоговые уровни:

| Уровень | Условие |
| --- | --- |
| `Safe` | Нет совпавших правил или grouped score ниже dangerous-порога. Низкие сигналы и неполнота проверки сохраняются; это не гарантия безопасности. |
| `Dangerous` | Совпало хотя бы одно правило, grouped score не ниже 4 и условия уровня `Critical` не выполнены. |
| `Critical` | Совпало явное critical-правило с эффективными разрешениями и без ограничения требуемых доступов режимом foreground-only. Сумма обычных доступов сама по себе не делает риск критическим. |

Примеры critical-комбинаций:

| Комбинация | Почему опасно |
| --- | --- |
| Геолокация в фоне + интернет | Возможность получать местоположение в фоне и передавать данные; факт передачи не установлен. |
| Микрофон + автозапуск/обход батареи + интернет | Долгая фоновая запись и канал вывода данных. |
| Камера + foreground service камеры + интернет | Съёмка с возможностью передачи. |
| Accessibility Service + интернет | Доступ к UI и потенциальное управление действиями пользователя. |
| Notification Listener + Overlay + интернет | Риск социальной инженерии и чтения уведомлений. |
| Полный доступ к файлам + persistence + интернет | Доступ к большому объёму данных и канал вывода. |

В каталоге 110 правил. Помимо календаря, контактов, SMS/MMS/WAP Push, журнала звонков, здоровья, физической активности, UWB, рекламы и системных ролей, отдельно учитываются выданные `GET_ACCOUNTS`, `READ_PHONE_STATE`, `ANSWER_PHONE_CALLS`, `ACCEPT_HANDOVER`, `com.android.voicemail.permission.ADD_VOICEMAIL`, `BLUETOOTH_SCAN`, `BLUETOOTH_CONNECT`, `NEARBY_WIFI_DEVICES` и подтверждённая установка APK без обязательного `QUERY_ALL_PACKAGES`. Для Wi-Fi действует нижняя граница Android 13. Новые доступы описываются в UI даже при низком итоговом риске. Дополнительных разрешений в manifest Agnosia не требуется.

`READ_EXTERNAL_STORAGE` учитывается на Android 12 и ниже независимо от target SDK, а на Android 13+ — при известном target SDK ниже 33. В UI этот доступ описан как чтение общих фото, видео и аудио. `WRITE_EXTERNAL_STORAGE` требует target SDK не выше 29, выдачи самого разрешения и подтверждённого `HasLegacyExternalStorageAccess`: inventory читает AppOp `android:legacy_storage`, неизвестный результат сохраняет как неполную проверку. Проверка режима применяется и к правилу записи, и к каналу сохранения данных. Искусственной верхней границы версии устройства для старых приложений нет. Чтение медиа и геометок считается в одной группе `media`; для выбранных фото и видео с `ACCESS_MEDIA_LOCATION` предусмотрено отдельное правило.

Фоновый доступ к датчикам тела и данным здоровья учитывается также без интернета. `BODY_SENSORS_BACKGROUND` и `READ_HEALTH_DATA_IN_BACKGROUND` эффективны только при выданном основном доступе, не заблокированном AppOps и не ограниченном режимом `ForegroundOnly`; один модификатор не подтверждает доступ к данным. Это исключает ложный critical для фонового чтения здоровья при разрешении только во время использования. Семантика сверена с [разрешениями Android](https://developer.android.com/reference/android/Manifest.permission), [доступом к датчикам в фоне](https://developer.android.com/health-and-fitness/health-services/background-body-sensors) и [изменениями Android 16](https://developer.android.com/about/versions/16/behavior-changes-16).

Перекрывающиеся правила считаются по группе, включая отдельные доступы к аккаунтам, состоянию телефона, соседним устройствам и установке APK вместе с их комбинациями; persistence и stealth не суммируются повторно между группами. Список разрешений установленного пакета не фильтруется словарём.

Индикатор риска остаётся на карточках пользовательских приложений. Системные приложения исключены из анализа Risk Engine. В окне приложения `AppRiskFindingsView` расположен перед `AppPermissionDetailsView` и изначально свёрнут. Открытие карточки даёт приоритет выбранному приложению. `AppRiskReportBuilder` объединяет результаты в понятные тематические разделы и различает выданные доступы, запросы и ограничения `ForegroundOnly`. Если часть проверки недоступна, отчёт показывает её состояние. Разрешения раскрываются отдельно.

`AndroidAppInventoryApi` получает из Android разрешения, их выдачу, AppOps и специальные доступы в текущем профиле. Невыданные чувствительные запросы показываются отдельно. Категории Android для игр, карт, новостей, аудио, видео и изображений помогают отметить нетипичные запросы. При неизвестной категории учитывается только однозначное сочетание MAIN и APP_MAPS либо APP_CALCULATOR внутри одного фильтра активности в проверенном манифесте. Категория не отменяет найденные возможности приложения.

Схема кеша 7 хранит явные чувствительные запросы отдельно от текущей применимости разрешений. Смена target SDK сама по себе не считается удалением разрешения. Для сравнения вызовов нужна полностью проверенная предыдущая версия. Отдельно сравниваются обращения к системам аналитики, идентификаторам и конкретным VPN-клиентам. Изменение списка VPN в профиле само по себе не считается обновлением кода.

При разборе DEX обращения за списком приложений и идентификатором образуют сочетание только внутри одного метода. Это не доказывает связь данных. Разные методы, чтение одной характеристики Build и наличие SDK сами по себе не дают такого вывода. Общая видимость приложений не учитывается повторно при оценке. Чтение буфера обмена, проверки настроек клавиатуры, специальных возможностей, режима разработчика, сети Wi-Fi и прокси вынесены в сворачиваемый раздел без дополнительных баллов. Системы аналитики распознаются по вызовам конкретных методов вне собственного пространства имён SDK.

Объявленные службы VPN и записи экрана сами по себе не подтверждают активное подключение или запись. Запрос доступа помощника к экрану также не означает, что доступ выдан. При проверке служб специальных возможностей учитывается профиль и UID приложения. Если Android не позволяет определить состояние доступа, отчёт сохраняет эту неопределённость.

`ApkPrivacyScanner` использует `AlphaOmega.ApkReader` для чтения бинарного манифеста и данных DEX. Манифесты и код проверяются в фоне. После загрузки каталога DashboardWorkspaceViewModel запускает последовательную проверку версий без готового результата. Фоновые запросы к рабочему профилю используют только Provider. Если список получен через Activity, профиль сам ставит свои приложения в очередь. Результаты попадают в интерфейс при следующем обновлении списка. Фоновая проверка не открывает карточки. При смене каталога, отключении модуля или открытии карточки фоновая очередь отменяется. После закрытия карточки очередь строится заново с учётом сохранённых результатов. Проверяются объявления видимости VPN-клиентов и служб, а в доступном DEX — обращения к списку приложений, проверкам VPN, идентификаторам, истории использования, аналитике и загрузке кода. Ссылка на API в коде показывает возможную функцию. Она не подтверждает запуск, сбор или передачу данных. Для проверки фактической видимости пакетов на поддерживаемых версиях Android используется `CanPackageQuery`. Системные приложения не исследуются.

Индекс ZIP читается последовательно. Из него отбираются манифест, DEX и встроенные библиотеки. Ограничения на часть APK составляют 60 000 записей, 12 МиБ индекса и 8192 отобранные записи. Для проверки берутся до 64 частей APK. Архивы не распаковываются на диск. Проверка манифеста ограничена двумя секундами, отдельный проход с кодом — 12 секундами, 32 файлами DEX и 64 МиБ байткода. Отдельный DEX ограничен 32 МиБ. Сканер повторно использует один буфер на 16 МиБ, передаёт парсеру фактическую длину данных, очищает использованную область после прохода и освобождает ссылку после простоя. Более крупные файлы получают отдельный массив.

Приложение с оставшимися DEX возвращается в конец очереди. Доступно до пяти проходов. Номер части APK, позиция записи, счётчики и результаты сохраняются между проходами. При тайм-ауте после частичного чтения DEX следующий проход начинается с этого файла. Если подсчёт файлов был прерван, метаданные перечитываются. При отмене пользователем незаконченный проход не публикуется. Постоянное ограничение размера не вызывает повторных попыток при каждом обновлении списка. Для временных ошибок предусмотрено не более двух повторов с интервалом от пяти минут.

Состояние основного кода относится к DEX. Счётчики прочитанных файлов включают частично разобранные. Известные цели вызовов через MethodHandle и некоторые стандартные точки вызова определяются по таблицам DEX. Если определить цель динамического вызова нельзя, это отражается отдельно. На границах ветвлений switch сканер сбрасывает сведения о значениях регистров. Встроенные библиотеки учитываются независимо. Для ELF32 и ELF64 проверяются заголовки и видимые динамические символы, включая JNI и ссылки на загрузку библиотек или запуск процессов. Ограничения составляют до 256 библиотек, 32 МиБ чтения на приложение и 2 МиБ на библиотеку. Для несжатых записей читаются нужные страницы, для сжатых — ограниченное начало потока. Машинные инструкции не анализируются. Наличие библиотеки или имени функции само по себе не повышает оценку риска.

Кеш хранится в `no_backup/risk-engine` каждого профиля. Проверяются схема кеша, версия, время установки и обновления, пути частей APK и состав распознаваемых VPN в профиле. Результат атомарно заменяет JSON предыдущей версии. Временный файл удаляется при ошибке записи. После прерывания процесса остатки убираются при следующей фоновой операции. Фоновая очистка удаляет записи только после подтверждения удаления приложения из профиля. События LauncherApps.Callback в активном окне объединяются перед обновлением списка. После обновления проверка отмечает новые запросы разрешений, новые VPN-цели и появление загрузки кода, когда есть данные предыдущей версии. Запрос отчёта передаётся в нужный профиль через команду `QueryAppRisk`. Для длительной проверки Provider поддерживает запуск, опрос и отмену операции.

Подтверждённые возможности, запросы доступа и режим `ForegroundOnly` получают разные формулировки. Противоречивые состояния одного сигнала не усиливают текст до утверждения о выданном доступе. Условия фонового чтения требуют подтверждения основного доступа. Для смешанных ограничений здоровья фон подтверждается по наличию хотя бы одного доступного в фоне типа данных и описывается как чтение части записей. История здоровья наследует ограничение основного доступа «во время использования», не превращаясь в ещё не выданный запрос. Передача через интернет относится только к данным из правил, в которых этот канал предусмотрен; дополнительные способы передачи сохраняются отдельно для наблюдаемого получения экрана. Неизвестное правило получает понятный запасной абзац без идентификатора. Состояние статической проверки отображается отдельно от сведений Android.

Доказательства находки ограничены входящими в правило разрешениями, префиксами, типом службы и наблюдаемыми сигналами. Все эффективные каналы передачи добавляются только при `RequireExfiltrationChannel`; явно требуемый интернет или иной канал уже входит в `RequiredPermissions`. Уровень находки учитывает относящиеся к правилу каналы. Общая оценка приложения сохраняет общий `ExfiltrationScore`. Кэш `AppItemViewModel.RiskReport` сбрасывается при обновлении снимка, состояния проверки, модуля и блокировки интернета. Полнота описаний проверяется независимой матрицей ожидаемых смыслов на 15 реальных наборах результатов движка.

Открытие карточки и изменение разрешений обновляют только оценку выбранного приложения в его профиле. Сначала приходит снимок разрешений с доступными результатами из кеша. При необходимости выполняется анализ кода, после которого разрешения читаются заново. При закрытии карточки запрос отменяется. Запоздалый результат не заменяет более свежую оценку. Ошибка обновления сохраняет прежние данные с предупреждением. Обычная обфускация и ошибка чтения не считаются признаком шифрования. Для этого сообщения нужна явная отметка зашифрованного DEX в архиве.

## Диагностика и журнал

`BoundedAppEventLogService` хранит последние 100 строк. Он импортирует события платформы из `AndroidAppLogArchive`, удаляет дубликаты по ID и форматирует записи с профилем, уровнем и тегом.

```text
12:40:18  INF  [PER/AgnosiaPlatformBridge] ...
12:40:20  WRN  [WRK/AgnosiaHiddenSession] ...
```

Журнал используется для пользовательской диагностики: понять, почему Android отклонил действие, какой профиль недоступен, почему приложение не заморозилось или почему VPN-клиент не принял команду.

Платформенный журнал пишет события в `AndroidAppLogArchive` с задержанным flush примерно 1 секунду и ограничением 100 записей на профиль. При открытии log overlay личный профиль загружает свои записи, затем, если рабочий профиль доступен и отвечает как profile owner, подтягивает рабочие записи через `QueryLogs`. `BoundedAppEventLogService` в UI импортирует их по ID, сортирует по времени и не показывает дубликаты при повторном обновлении.

## Отказоустойчивость

Большая часть Android-операций может быть отклонена системой, профилем или сторонним приложением. Поэтому Agnosia старается не считать действие успешным только по факту запуска Intent.

| Ситуация | Поведение |
| --- | --- |
| Рабочий профиль создан, но не отвечает | Приложение помечает профиль как требующий удаления или повторной настройки. |
| Потерян HMAC-ключ | Межпрофильные команды завершаются fail closed; пользователь повторно настраивает рабочий профиль. |
| DPM Activity-target рабочего профиля недоступен | Команда завершается ошибкой без локального выполнения данных рабочего профиля. |
| APK после установки ещё не виден | `DummyActivity` ждёт доступности пакета с ограниченным числом повторов перед скрытием. |
| Скрытие после установки не прошло сразу | Повторные попытки скрытия выполняются ограниченное время. |
| Usage Access отсутствует до запуска | Запуск пользовательского рабочего приложения через Agnosia отклоняется до изменения видимости; пакет сохраняет прежнее hidden-состояние. |
| Usage Access потерян во время сессии | Приложение не скрывается по неподтверждённому таймауту; durable active-сессия сохраняется до screen-lock safety net или явной заморозки. |
| Сервис был перезапущен | Snapshot восстанавливает active/reservation, pending-hide и outbox. Системный alarm удерживает callback между перезапусками процесса; личный профиль повторяет восстановление из durable owner. |
| Логирование повреждено или отключено | Повреждённый JSON журнала очищается, при отключении логирования записи удаляются. |
| Версия Agnosia в рабочем профиле устарела | Личный профиль пытается переустановить актуальный APK в рабочий профиль и повторить owner-check. |
| Activity-команда стартует, пока `MainActivity` не resumed | Запрос ставится в очередь, а устаревшие фоновые icon-запросы могут быть отменены. |
| Transient VPN не смог отключить активный VPN | Запуск рабочего приложения отменяется, чтобы не обещать скрытие VPN-состояния. |
| Второй hidden-launch начат до завершения первого | Он наследует durable VPN restore obligation; после success становится новым owner, а устаревший callback первой сессии игнорируется. |
| File Shuttle показывает пустой root | Проверяются `AgnosiaFileShuttleClientBroker`, `AgnosiaCrossProfileDocumentsProvider`, действия `START_FILE_SHUTTLE_*`, ошибки фонового запуска Activity (`BAL_BLOCK`), тайм-ауты, `MANAGE_EXTERNAL_STORAGE` и состояние модуля в обоих профилях. |

## Коротко о главном потоке

```text
1. Пользователь создаёт рабочий профиль.
2. Agnosia становится profile owner и применяет политики.
3. Пользователь копирует пользовательское приложение в рабочий профиль.
4. Agnosia скрывает рабочую копию при включённой изоляции.
5. Пользователь запускает приложение из карточки или виджета.
6. Agnosia временно показывает пакет, при необходимости отключает VPN и запускает приложение.
7. Монитор ждёт, пока пользователь покинет приложение.
8. Пакет снова скрывается, overlay убирается, VPN при необходимости запускается обратно.
```
