FROM postgres:17
ADD --chmod=644 --checksum=sha256:90a6f1a7978a1b1b096dca6c57511ca48d3b8cf052f8e704baf358f34ea2f21b https://truststore.pki.rds.amazonaws.com/global/global-bundle.pem /etc/ssl/certs/rds-global-bundle.pem
COPY db /schema
COPY infra/aws/migrate.sh /migrate.sh
USER postgres
ENTRYPOINT ["bash", "/migrate.sh"]
