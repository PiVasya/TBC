FROM publish AS rpm-build
RUN apt-get update && apt-get install -y --no-install-recommends rpm && rm -rf /var/lib/apt/lists/*
RUN mkdir -p /rpmbuild/BUILD /rpmbuild/BUILDROOT /rpmbuild/RPMS /rpmbuild/SOURCES /rpmbuild/SPECS /rpmbuild/SRPMS \
 && cp /publish/BotCode /rpmbuild/SOURCES/BotCode
COPY bot.spec /rpmbuild/SPECS/bot.spec
RUN rpmbuild -bb --define '_topdir /rpmbuild' /rpmbuild/SPECS/bot.spec \
 && cp /rpmbuild/RPMS/x86_64/*.rpm /artifact

FROM scratch AS rpm-artifact
COPY --from=rpm-build /artifact /artifact
