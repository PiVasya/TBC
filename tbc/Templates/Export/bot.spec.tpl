%global _build_id_links none
%global __os_install_post %{nil}
Name: __PACKAGE__
Version: 1.0
Release: 1
Summary: Standalone Telegram bot exported by TBC
License: Unspecified
BuildArch: x86_64
AutoReqProv: no
Requires: glibc, libgcc, libstdc++, openssl-libs, zlib, libicu, krb5-libs
Source0: BotCode
%description
Standalone generated Telegram bot with its own local database.
%prep
%build
%install
install -D -m 0755 %{SOURCE0} %{buildroot}%{_bindir}/%{name}
%files
%{_bindir}/%{name}
