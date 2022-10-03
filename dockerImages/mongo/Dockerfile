FROM docker.io/mongo:5.0 as runtime

ENV MONGO_INITDB_ROOT_USERNAME myuser
ENV MONGO_INITDB_ROOT_PASSWORD mypassword
ENV MONGO_INITDB_DATABASE Journals

ADD dockerImages/mongo/setup.sh /docker-entrypoint-initdb.d/
COPY dockerImages/mongo/Data /docker-entrypoint-initdb.d/Data/