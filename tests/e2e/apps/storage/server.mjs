// Scenario 62's file storage app: what S3 code written for AWS does, with only the variables Gitberth sets. GET /check
// writes, lists and reads a file, uploads one in parts, makes a presigned URL and tries another bucket; GET /file?key=
// reads a file back (after a restore); anything else answers "storage app".
import http from "node:http";
import {
  S3Client, PutObjectCommand, GetObjectCommand, ListObjectsV2Command, CreateMultipartUploadCommand, UploadPartCommand,
  CompleteMultipartUploadCommand,
} from "@aws-sdk/client-s3";
import { getSignedUrl } from "@aws-sdk/s3-request-presigner";

const env = process.env;
// As an app sets it up for an S3-compatible store: its address, region and key from S3_*, path-style addressing.
const s3 = new S3Client({
  endpoint: env.S3_ENDPOINT,
  region: env.S3_REGION,
  forcePathStyle: env.S3_FORCE_PATH_STYLE === "true",
  credentials: { accessKeyId: env.S3_ACCESS_KEY_ID, secretAccessKey: env.S3_SECRET_ACCESS_KEY },
});
const Bucket = env.S3_BUCKET;

async function failure(call) {
  try {
    await call();
    return "allowed";
  } catch (e) {
    return String(e?.name ?? e?.Code ?? e?.message ?? e);
  }
}

async function check(other) {
  const out = { bucket: Bucket };
  const Key = "gbe2e/hello.txt";
  const put = await s3.send(new PutObjectCommand({ Bucket, Key, Body: "hello from the app", ContentType: "text/plain" }));
  out.put = Boolean(put.ETag);
  // A file in parts, as big uploads go.
  const parts = await s3.send(new CreateMultipartUploadCommand({ Bucket, Key: "gbe2e/parts.txt" }));
  const one = await s3.send(new UploadPartCommand({ Bucket, Key: "gbe2e/parts.txt", UploadId: parts.UploadId, PartNumber: 1, Body: "in parts" }));
  await s3.send(new CompleteMultipartUploadCommand({ Bucket, Key: "gbe2e/parts.txt", UploadId: parts.UploadId, MultipartUpload: { Parts: [{ ETag: one.ETag, PartNumber: 1 }] } }));
  out.parts = await (await s3.send(new GetObjectCommand({ Bucket, Key: "gbe2e/parts.txt" }))).Body.transformToString();
  const listed = await s3.send(new ListObjectsV2Command({ Bucket, Prefix: "gbe2e/" }));
  out.list = (listed.Contents ?? []).map((o) => o.Key).sort();
  const got = await s3.send(new GetObjectCommand({ Bucket, Key }));
  out.get = await got.Body.transformToString();
  out.contentType = got.ContentType;
  // A link a browser opens for 10 minutes, signed for the server's LAN address.
  out.presigned = await getSignedUrl(s3, new GetObjectCommand({ Bucket, Key }), { expiresIn: 600 });
  // Another app's bucket: refused to this app's key.
  if (other) out.other = await failure(() => s3.send(new ListObjectsV2Command({ Bucket: other })));
  if (other) out.otherWrite = await failure(() => s3.send(new PutObjectCommand({ Bucket: other, Key: "x.txt", Body: "x" })));
  out.env = { endpoint: env.S3_ENDPOINT, sameEndpoint: env.S3_ENDPOINT === env.AWS_ENDPOINT_URL_S3, sameKey: env.S3_ACCESS_KEY_ID === env.AWS_ACCESS_KEY_ID };
  return out;
}

http.createServer(async (req, res) => {
  const url = new URL(req.url, "http://localhost");
  try {
    if (url.pathname === "/check") {
      const body = JSON.stringify(await check(url.searchParams.get("other")));
      res.writeHead(200, { "content-type": "application/json" }).end(body);
    } else if (url.pathname === "/file") {
      const got = await s3.send(new GetObjectCommand({ Bucket, Key: url.searchParams.get("key") }));
      res.writeHead(200, { "content-type": "text/plain" }).end(await got.Body.transformToString());
    } else {
      res.writeHead(200, { "content-type": "text/plain" }).end("storage app");
    }
  } catch (e) {
    res.writeHead(200, { "content-type": "application/json" }).end(JSON.stringify({ error: String(e?.name ?? "") + ": " + String(e?.message ?? e) }));
  }
}).listen(Number(env.PORT ?? 3000));
