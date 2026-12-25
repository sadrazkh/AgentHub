#!/bin/bash
# healthcheck PORT PATH STATUS. The .NET image has no curl.
exec 3<>"/dev/tcp/127.0.0.1/$1" || exit 1
printf 'GET %s HTTP/1.1\r\nHost: healthcheck.invalid\r\nConnection: close\r\n\r\n' "$2" >&3
read -r -t 4 _ status _ <&3
[ "${status:-}" = "$3" ]
