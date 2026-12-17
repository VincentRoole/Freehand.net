#!/bin/sh
# Собрать самодостаточный freehand-harbor для контейнеров Harbor (linux-x64) рядом с адаптером.
# Нужны .NET 11 SDK и пакеты runtime для linux-x64 (при отсутствии — доступ в NuGet).
set -eu
cd "$(dirname "$0")/../.."
dotnet publish src/Freehand.Harbor -c Release -r linux-x64 --self-contained true \
  -o integrations/harbor/runtime/freehand-harbor
