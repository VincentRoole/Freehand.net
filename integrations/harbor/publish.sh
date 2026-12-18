#!/bin/sh
# 在适配器旁构建自包含的 freehand-harbor，供 Harbor 容器（linux-x64）使用。
# 需要 .NET 11 SDK 和 linux-x64 的运行时包（若缺失则需访问 NuGet）。
set -eu
cd "$(dirname "$0")/../.."
dotnet publish src/Freehand.Harbor -c Release -r linux-x64 --self-contained true \
  -o integrations/harbor/runtime/freehand-harbor
