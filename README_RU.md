# TorrServer.Emby

Плагин Emby для синхронизации содержимого TorrServer
с библиотеками Emby посредством STRM-файлов.

## Возможности
- Получение списка торрентов из TorrServer.
- Разбор фильмов и сериалов.
- Создание STRM-файлов.
- Раздельные каталоги фильмов и сериалов.
- Периодическая синхронизация.
- Манифесты созданных плагином файлов.

## Требования
- Emby Server 4.10.1.0 (проверенная версия).
- TorrServer с доступным HTTP API.
- .NET 8 SDK для сборки.

## Установка
1. Скачайте DLL из раздела Releases.
2. Поместите её в каталог plugins Emby.
   Для Docker обычно это /config/plugins/.
3. Перезапустите Emby.
4. Откройте настройки TorrServer.Emby.
5. Укажите адрес TorrServer и пути к каталогам.
6. Включите плагин и сохраните настройки.
7. Добавьте каталоги в библиотеки Emby и выполните сканирование.

## Настройки
- Enabled — включение синхронизации.
- TorrServerUrl — адрес TorrServer.
- FilmsPath — путь к фильмам внутри Emby.
- SeriesPath — путь к сериалам внутри Emby.
- SyncIntervalMinutes — интервал синхронизации в минутах.

Для Docker указывайте пути внутри контейнера.
Emby должен иметь право записи в каталоги.

## Сборка
Поместите совместимые DLL из Emby в /refs/:
MediaBrowser.Common.dll, MediaBrowser.Controller.dll,
MediaBrowser.Model.dll, Emby.Web.GenericEdit.dll,
Emby.Media.Model.dll.

Затем выполните:
dotnet build src/TorrServer.Emby.csproj -c Release

## Лицензия
MIT. См. LICENSE.
