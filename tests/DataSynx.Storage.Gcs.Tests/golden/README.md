# Google V4 signing conformance vectors

`gcs-v4-signatures.json` and `gcs-test-service-account.not-a-test.json` are copied unchanged from
[googleapis/conformance-tests](https://github.com/googleapis/conformance-tests) (`storage/v1/`, commit
`998891a8dae00df121e460420cceb0abfc4e2ea1`), licensed under the Apache License 2.0. The service-account key is
Google's deliberately public test key for a dummy project: it opens nothing.

They validate DataSynx's **independent** V4 signature verifier (`GoogleV4Verifier`), which then checks that every
GCS ticket is a correctly signed URL with `Content-MD5` bound into the signature.
