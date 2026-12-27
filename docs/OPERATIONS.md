# Эксплуатационный контракт Jmaka

## Доступ

В `Production` сервис закрыт HTTP Basic Auth. Обязательная переменная:

- `JMAKA_AUTH_PASSWORD` — пароль;
- `JMAKA_AUTH_USERNAME` — имя пользователя, по умолчанию `jmaka`.

Анонимный режим разрешается только явным `JMAKA_ALLOW_ANONYMOUS=true` в доверенной изолированной сети. Installer Ubuntu генерирует пароль и сохраняет окружение в `/etc/jmaka/jmaka-<instance>.env` с mode `0600`.

## Хранилище и очереди

- JSON state находится в `<JMAKA_STORAGE_ROOT>/data` и публикуется атомарно с backup/quarantine при повреждении.
- FFmpeg processing queue: `data/ffmpeg-jobs.json`.
- Upload normalization queue: `data/upload-normalize-jobs.json`, bounded capacity `8`.
- До завершения нормализации новая загрузка хранится в закрытом каталоге `data`. Сервисы очереди публикуют только законченные MP4. Удаление активного видео или шаблона возвращает HTTP 409.
- При нескольких дорожках, сдвиге звука или неизвестной длительности загрузка временно требует места для двух MP4. Звук добавляется к уже закодированному видео. При отсутствии прогресса нормализации FFmpeg останавливается через `JMAKA_FFMPEG_IDLE_TIMEOUT_SEC` секунд (по умолчанию 120).
- После рестарта восстанавливаются ожидающие задания с действующим сроком обработки. Прерванные выполнявшиеся задания получают `FAILED/service_restarted`. Временные файлы активных заданий исключены из очистки.
- Если основной JSON повреждён, приложение изолирует файл и останавливает запуск. Восстановите проверенную копию из `.bak` или резервного хранилища. Повторный запуск не создаёт пустой документ поверх истории восстановления.
- `JMAKA_RETENTION_HOURS` задаёт retention, по умолчанию `48` часов. Hosted maintenance удаляет просроченные video/output/temp/passlog/edit-preview и сироты.
- При штатном удалении видео промежуточный файл с суффиксом `.jmaka-delete-<guid>` нужен для отката. Во время запуска приложение автоматически завершит удаление или вернёт исходное имя по записи в истории. Не удаляйте эти файлы вручную при восстановлении.
- При склейке из трёх и более отрезков или работе с малым запасом памяти предусмотрите место в `video-out` для промежуточных MKV. Лимит размера относится к готовому MP4. [ADR-0005](decisions/0005-video-timeline-export.md) описывает расчёт размера, формат кадра и коды отказов.

## Импорт AVIF и HEIC

В пакете для Ubuntu 24.04 x64 рядом с `Jmaka.Api.dll` должны быть `LibHeifSharp.dll` и `libheif.so`. Для Windows x64 нативная библиотека называется `heif.dll`. Системные расширения изображений не требуются. Кодек загружается при первом обращении к новому формату. Проверка готовности сервиса сама по себе не подтверждает возможность декодирования.

Если кодек недоступен, загрузка AVIF и HEIC возвращает HTTP 503 с кодом `heif_unavailable`. Проверьте комплектность публикации и соответствие архитектуры ОС. Восстановите согласованный набор библиотек из того же пакета и перезапустите процесс. Ошибка HTTP 400 с кодом `invalid_image` означает неподдерживаемый файл или превышение лимита. Условия распространения и платформы описаны в [ADR-0004](decisions/0004-avif-heic-import.md).

## Health

- `GET /health/live` — процесс отвечает.
- `GET /health/ready` — writable storage, JSON stores, OknoFix template и `ffmpeg`/`ffprobe` готовы. При ошибке возвращается `503` с классами failures.

Health endpoints наследуют Production Basic Auth. Скрипты install/update читают credentials из root-only environment file и не печатают Authorization header.

## Обновление

`deploy/ubuntu24/update-instance.sh` требует SHA-256, валидирует архив, распаковывает в staging, делает rename-backup, переключает app, проверяет readiness и автоматически откатывает все переключённые instances при сбое. Live deployment не входит в локальный validation gate.

Проверяйте SHA-256 по файлу `.sha256` рядом с архивом или передавайте ожидаемую сумму через `--sha256`. При неудачном восстановлении сохраните каталоги резервных копий и проверьте состояние каждой службы вручную. Автоматический откат приложения не восстанавливает пользовательское хранилище из резервной копии.

## Проверки

Для полной проверки требуются .NET 10, Node.js 22.12+ или 24, Chromium для Playwright, ShellCheck и доступные в `PATH` утилиты FFmpeg и ffprobe. Без медиаутилит xUnit помечает интеграционные тесты видео как пропущенные.

```powershell
dotnet restore Jmaka.slnx
dotnet format Jmaka.slnx --verify-no-changes --no-restore
dotnet build Jmaka.slnx -c Release --no-restore
dotnet test Jmaka.slnx -c Release --no-build --no-restore
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\smoke-api-version.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\deploy-safety-contract.ps1
npm --prefix tests/ui ci
npm --prefix tests/ui exec -- playwright install chromium
npm --prefix tests/ui test
npm --prefix tests/ui run video
```

Сценарии Playwright запускают отдельный локальный экземпляр из Release-сборки с временным хранилищем и синтетическими изображениями. В `tests/ui` команда `npm test` проверяет работу инструментов и делает 32 снимка. Входящий в неё сценарий `npm run heif` отдельно проверяет выбор файлов, перетаскивание, вставку, Crop, откат неудачной пачки и прозрачность PNG. Команда `npm run video` проверяет отказ для TIFF на обоих маршрутах, правки нескольких клипов, совпадение предпросмотра с кадрами MP4, HEIC-шаблон, звук, лимит размера, возобновление опроса после перезагрузки и отмену реального задания.

Снимки хранятся в `tests/ui/artifacts` или `JMAKA_UI_ARTIFACTS`. Для сравнения в одной и той же среде выполните из `tests/ui` команду `npm run baseline` после просмотра эталонов. После следующего `npm run matrix` выполните `npm run diff`. Отличия и отсутствие файлов дают ненулевой код завершения.

## Аудит зависимостей

CI и release выполняют `bash .github/scripts/nuget-audit.sh` с `jq`. Допустимы только точные сочетания пакета, разрешённой версии и идентификатора GHSA из `.github/nuget-audit-allowlist.txt`. Для ImageSharp 3.1.12 зарегистрированы пять предыдущих исключений по [ADR-0002](decisions/0002-nuget-audit-allowlist.md) и одно исключение для заблокированного TIFF по [ADR-0003](decisions/0003-crop-and-media-boundaries.md).

Исключения действуют только для этого скрипта. `dotnet build -warnaserror` по-прежнему останавливается на NU1902/NU1903. При смене библиотеки или версии пересмотрите список и удалите потерявшие силу исключения.
