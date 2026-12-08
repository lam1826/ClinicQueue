\encoding UTF8
-- Chạy MỘT LẦN bằng tài khoản quản trị PostgreSQL (thường là postgres):
--   psql -U postgres -h localhost -f db/00-tao-csdl.sql
-- psql sẽ hỏi mật khẩu cho tài khoản clinicqueue. Mật khẩu không được ghi vào Git.
\prompt 'Mat khau cho tai khoan clinicqueue: ' clinicqueue_password
CREATE ROLE clinicqueue LOGIN PASSWORD :'clinicqueue_password';
CREATE DATABASE clinicqueue OWNER clinicqueue ENCODING 'UTF8';
