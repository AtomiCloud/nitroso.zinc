{
  description = "Nitroso Zinc";
  inputs = {
    # util
    flake-utils.url = "github:numtide/flake-utils";
    treefmt-nix.url = "github:numtide/treefmt-nix";
    pre-commit-hooks.url = "github:cachix/pre-commit-hooks.nix";

    # registry
    nixpkgs-2505.url = "nixpkgs/nixos-25.05";
    nixpkgs-unstable.url = "nixpkgs/nixos-unstable";
    atomipkgs.url = "github:AtomiCloud/nix-registry/v2";

    # Faster dotnetlint only (registry v6). The rest of the tools stay on v2, so nothing else moves.
    atomipkgs-lint.url = "github:AtomiCloud/nix-registry/v6";
    atomipkgs-lint.inputs.nixpkgs-2605.follows = "nixpkgs-2505";
    atomipkgs-lint.inputs.nixpkgs-unstable.follows = "nixpkgs-unstable";
    atomipkgs-lint.inputs.flake-utils.follows = "flake-utils";
    atomipkgs-lint.inputs.treefmt-nix.follows = "treefmt-nix";
    atomipkgs-lint.inputs.pre-commit-hooks.follows = "pre-commit-hooks";

  };
  outputs =
    { self

      # utils
    , flake-utils
    , treefmt-nix
    , pre-commit-hooks

      # registries
    , atomipkgs
    , atomipkgs-lint
    , nixpkgs-2505
    , nixpkgs-unstable

    } @inputs:
    (flake-utils.lib.eachDefaultSystem
      (
        system:
        let
          pkgs-2505 = nixpkgs-2505.legacyPackages.${system};
          pkgs-unstable = nixpkgs-unstable.legacyPackages.${system};
          atomi = atomipkgs.packages.${system};
          atomi-lint = atomipkgs-lint.packages.${system};
          pre-commit-lib = pre-commit-hooks.lib.${system};
        in
        let pkgs = pkgs-2505; in
        with rec {
          pre-commit = import ./nix/pre-commit.nix {
            inherit packages pre-commit-lib formatter;
          };
          formatter = import ./nix/fmt.nix {
            inherit treefmt-nix pkgs;
          };
          packages = import ./nix/packages.nix
            {
              inherit pkgs atomi atomi-lint pkgs-2505 pkgs-unstable;
            };
          env = import ./nix/env.nix {
            inherit pkgs packages;
          };
          devShells = import ./nix/shells.nix {
            inherit pkgs env packages;
            shellHook = checks.pre-commit-check.shellHook;
          };
          checks = {
            pre-commit-check = pre-commit;
            format = formatter;
          };
        };
        {
          inherit checks formatter packages devShells;
        }
      )
    )
  ;

}
