ARG ALPINE_IMAGE=alpine:3.24.0@sha256:a2d49ea686c2adfe3c992e47dc3b5e7fa6e6b5055609400dc2acaeb241c829f4
FROM ${ALPINE_IMAGE}
ARG ALPINE_IMAGE
ARG DOTNET_SDK_VERSION=11.0.100

ENV PATH="/opt/dotnet:$PATH" \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
    DOTNET_SDK_VERSION=${DOTNET_SDK_VERSION}

RUN apk add --no-cache bash binutils build-base bzip2-dev bzip2-static brotli-dev brotli-static \
    ca-certificates clang cmake curl font-dejavu fontconfig g++ libgcc-static libpng-dev libpng-static \
    linux-headers lld openssl-dev openssl-libs-static pkgconf python3 strace unzip zip zlib-dev zlib-static \
    && curl --fail --location --retry 5 https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh \
    && bash /tmp/dotnet-install.sh --version "$DOTNET_SDK_VERSION" --install-dir /opt/dotnet \
    && test "$(/opt/dotnet/dotnet --version)" = "$DOTNET_SDK_VERSION" \
    && rm -f /tmp/dotnet-install.sh \
    && { \
        printf 'Base image: %s\n' "$ALPINE_IMAGE"; \
        printf 'Alpine: '; cat /etc/alpine-release; \
        printf 'musl: '; apk info -v musl; \
        printf '.NET SDK: '; /opt/dotnet/dotnet --version; \
        printf 'DOTNET invariant mode: %s\n' "$DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"; \
        printf 'GCC: '; gcc --version | head -n 1; \
        printf 'G++: '; g++ --version | head -n 1; \
        printf 'Clang: '; clang --version | head -n 1; \
        printf 'CMake: '; cmake --version | head -n 1; \
        printf 'pkg-config: '; pkg-config --version; \
        printf 'Target: '; gcc -dumpmachine; \
        apk info -v | sort; \
    } > /etc/tscutter-musl-toolchain.txt
