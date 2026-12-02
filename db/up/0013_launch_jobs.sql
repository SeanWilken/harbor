-- Quick Launch can start a session on the host (a detached tmux session the client attaches to).
alter table job drop constraint job_kind_check;
alter table job add constraint job_kind_check check (kind in ('fetch', 'pull', 'diff', 'role', 'release', 'launch'));
