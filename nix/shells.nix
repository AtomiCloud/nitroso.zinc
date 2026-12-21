{ pkgs, packages, env, shellHook }:
with env;
{
  default = pkgs.mkShell {
    buildInputs = system ++ main ++ lint ++ dev ++ infra;
    inherit shellHook;
  };
  ci = pkgs.mkShell {
    # LocalPostgresFact starts a private Unix-socket-only database in CI.
    buildInputs = system ++ main ++ lint ++ [ pkgs.postgresql_17 ];
    inherit shellHook;
  };
  releaser = pkgs.mkShell {
    buildInputs = system ++ main ++ lint ++ releaser;
    inherit shellHook;
  };
}
