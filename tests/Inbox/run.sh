#!/bin/sh
set -eu
CDPATH= cd -- "$(dirname -- "$0")"
# Core también fija paquetes AOT: conservá su lock usando obj/ en cada proyecto.
exec dotnet run --project Inbox.Tests.csproj -c Release -p:NuGetLockFilePath=obj/inbox-run.packages.lock.json
