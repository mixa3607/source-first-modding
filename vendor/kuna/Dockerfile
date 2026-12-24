FROM rust:1.92.0-bookworm AS build
WORKDIR /src
COPY sources/ ./
RUN --mount=type=cache,target=/usr/local/cargo/registry \
    --mount=type=cache,target=/usr/local/cargo/git \
    --mount=type=cache,target=/src/decompiler/target \
    cd decompiler && \
    cargo build --release --locked -p kuna-slacomp && \
    ./target/release/slacomp -a /src/specs && \
    touch /src/specs && \
    cargo build --release --locked -p kuna-cli --bin kuna --features embed-specs && \
    mkdir -p /out && \
    cp ./target/release/kuna /out/kuna

FROM scratch
COPY --from=build /out/ /
