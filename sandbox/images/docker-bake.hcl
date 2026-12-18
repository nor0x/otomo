# Builds both sandbox images in one go (spec 09 §5.5, spec 22 DP-04); `full` builds FROM the `base` target directly, so
# no registry or local image is needed in between. From the repository root:
#   docker buildx bake -f sandbox/images/docker-bake.hcl --load
# CI (.github/workflows/images.yml) sets the platform, the version and the registry cache with --set.

variable "OTOMO_VERSION" {
  # Release version for sandboxd's /v1/health (spec 22 §5.4); empty uses Directory.Build.props.
  default = ""
}

variable "TAG" {
  default = "dev"
}

group "default" {
  targets = ["base", "full"]
}

target "base" {
  context    = "."
  dockerfile = "sandbox/images/base/Dockerfile"
  args       = { OTOMO_VERSION = OTOMO_VERSION }
  tags       = ["otomo-sandbox-base:${TAG}"]
}

target "full" {
  context    = "."
  dockerfile = "sandbox/images/full/Dockerfile"
  contexts   = { "otomo-sandbox-base" = "target:base" }
  args       = { BASE_IMAGE = "otomo-sandbox-base" }
  tags       = ["otomo-sandbox-full:${TAG}"]
}
