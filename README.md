# DiskScope

DiskScope — анализатор дискового пространства для Windows с интерактивной картой файлов и папок.

## Запуск

1. Скачайте [DiskScope.exe](https://github.com/BYlbyshik/DiskScope/releases/latest/download/DiskScope.exe).
2. Запустите EXE на Windows x64 с установленным [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0).
3. Выберите диск и нажмите **Сканировать** или выберите отдельную папку.

Двойной щелчок по папке на карте или в списке открывает её содержимое. Во вкладках **Крупные файлы** и **Типы** видны крупнейшие файлы и размеры по расширениям. Правый щелчок даёт доступ к Проводнику и копированию пути. Остановка сохраняет частичные результаты текущего обхода.

Карта и таблица показывают логические размеры файлов. Жёсткие ссылки считаются отдельно. Свободное место на диске берётся из Windows.

## Сборка

Для сборки нужен .NET 8 SDK или новее. Из корня репозитория выполните:

    dotnet publish DiskScope.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None
