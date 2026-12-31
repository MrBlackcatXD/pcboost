# PC Boost

**RU** · [EN below](#english)

Утилита для Windows 10/11 в одном окне: очистка системы, информация о железе, настройка Проводника, автозагрузка, мониторинг и оверлей. Написана на C# (WinForms), без внешних зависимостей, собирается штатным компилятором `csc.exe` из .NET Framework 4.x.

> Проект в разработке: не все функции проверялись на разном железе. Перед изменениями системы делайте точку восстановления.

## Возможности

| Раздел | Что делает |
|---|---|
| Приветствие | Краткий обзор и быстрые действия |
| Очистка Windows | Временные файлы, кэши браузеров и Windows Update, корзина, DNS-кэш и др. |
| YouTube, Discord, Telegram | Помощники для доступа к сервисам (используют сторонние проекты, см. ниже) |
| PC Config | Интерактивная схема ПК: процессор, плата, память, видеокарта, накопители, блок питания; температуры, SMART, ссылки на драйверы |
| Настройка проводника | Переключатели настроек Проводника и схематичный предпросмотр «выключено / включено» |
| Автозагрузка | Просмотр и отключение программ автозапуска |
| Оптимизация | Настройки производительности системы |
| Мониторинг и оверлей | Загрузка CPU/GPU/RAM, температуры, FPS поверх игр |
| Скриншот | Снимки экрана с отправкой в Discord (webhook) и Telegram |
| Файл подкачки | Авто, свой размер, отключение; текущее использование |

Интерфейс на русском и английском.

## Требования

- Windows 10 или 11 (x64)
- .NET Framework 4.x (входит в Windows)
- Права администратора: приложение запрашивает их при запуске, так как меняет системные настройки

## Скачать

Готовый `PC-Boost.exe` и контрольная сумма SHA-256 лежат в разделе [Releases](../../releases/latest).

Файл не подписан цифровой подписью, поэтому Windows SmartScreen и некоторые антивирусы могут показать предупреждение. Проверьте SHA-256 из релиза и при сомнениях соберите программу из исходников.


```

## Логи и настройки

Настройки и логи хранятся в `%APPDATA%\PCBoost` (`settings.txt`, `error.log`). Окно «О программе» показывает версию сборки и пути.

## Сторонние проекты

Некоторые функции открывают страницы или скачивают компоненты сторонних проектов, например [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor), [zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) и [tg-ws-proxy](https://github.com/Flowseal/tg-ws-proxy). У них свои лицензии и условия, они не входят в этот репозиторий.

## Лицензия

[MIT](LICENSE). 

---

## English

PC Boost is an all-in-one Windows 10/11 utility (C#, WinForms): system cleanup, an interactive PC hardware diagram, Explorer tweaks with a before/after preview, startup manager, monitoring and an in-game overlay, screenshots to Discord/Telegram, and page file settings.

- **Requirements:** Windows 10/11 x64, .NET Framework 4.x (built into Windows), administrator rights.
- **Download:** see [Releases](../../releases/latest). The exe is unsigned, so SmartScreen may warn; verify the SHA-256 published with each release.
- **Build:** run `src\Build.bat` (uses the `csc.exe` that ships with Windows). CI builds every push; pushing a tag like `v1.0.0` publishes a release.
- **Status:** work in progress. Create a restore point before applying system changes.
- **License:** MIT.
