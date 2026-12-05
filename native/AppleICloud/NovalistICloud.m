#import <CommonCrypto/CommonDigest.h>
#import <Foundation/Foundation.h>
#import <Security/SecTask.h>
#include <node_api.h>
#include <stdlib.h>
#include <string.h>

typedef struct {
    napi_async_work work;
    napi_deferred promise;
    char *path;
    char accountId[2 * CC_SHA256_DIGEST_LENGTH + 1];
    const char *error;
} Resolution;

static NSString *const ContainerId = @"iCloud.com.novalist.fork";

static BOOL CanAccessContainer(void) {
    SecTaskRef task = SecTaskCreateFromSelf(NULL);
    if (!task) return NO;
    id containers = CFBridgingRelease(SecTaskCopyValueForEntitlement(
        task, CFSTR("com.apple.developer.ubiquity-container-identifiers"), NULL));
    CFRelease(task);
    return [containers isKindOfClass:[NSArray class]] && [containers containsObject:ContainerId];
}

static void Resolve(napi_env env, void *data) {
    Resolution *resolution = data;
    @autoreleasepool {
        if (!CanAccessContainer()) {
            resolution->error = "This build cannot access Novalist’s iCloud Drive folder. Install a build signed for Novalist’s iCloud container.";
            return;
        }
        NSFileManager *files = [[NSFileManager alloc] init];
        id identity = files.ubiquityIdentityToken;
        if (!identity) {
            resolution->error = "Sign in to your Apple Account and turn on iCloud Drive in System Settings.";
            return;
        }

        NSURL *container = [files URLForUbiquityContainerIdentifier:ContainerId];
        if (!container) {
            resolution->error = "Novalist could not open its iCloud Drive folder. Check iCloud Drive in System Settings and use a build signed for Novalist’s iCloud container.";
            return;
        }
        if (![identity isEqual:files.ubiquityIdentityToken]) {
            resolution->error = "The iCloud account changed. Retry after iCloud Drive has finished signing in.";
            return;
        }
        NSData *encoded = [NSKeyedArchiver archivedDataWithRootObject:identity requiringSecureCoding:NO error:NULL];
        if (!encoded || encoded.length == 0 || encoded.length > 65536) {
            resolution->error = "Novalist could not verify the iCloud account on this Mac.";
            return;
        }

        NSURL *documents = [container URLByAppendingPathComponent:@"Documents" isDirectory:YES];
        __block BOOL ready = NO;
        NSFileCoordinator *coordinator = [[NSFileCoordinator alloc] initWithFilePresenter:nil];
        [coordinator coordinateWritingItemAtURL:documents options:0 error:NULL byAccessor:^(NSURL *url) {
            ready = [files createDirectoryAtURL:url withIntermediateDirectories:YES attributes:nil error:NULL];
        }];
        if (!ready || !documents.fileSystemRepresentation) {
            resolution->error = "Novalist could not create its Documents folder in iCloud Drive.";
            return;
        }
        if (![identity isEqual:files.ubiquityIdentityToken]) {
            resolution->error = "The iCloud account changed. Retry after iCloud Drive has finished signing in.";
            return;
        }

        resolution->path = strdup(documents.fileSystemRepresentation);
        if (!resolution->path) {
            resolution->error = "Novalist could not resolve its iCloud Drive folder.";
            return;
        }
        unsigned char digest[CC_SHA256_DIGEST_LENGTH];
        CC_SHA256(encoded.bytes, (CC_LONG)encoded.length, digest);
        const char *hex = "0123456789abcdef";
        for (size_t i = 0; i < sizeof(digest); i++) {
            resolution->accountId[2 * i] = hex[digest[i] >> 4];
            resolution->accountId[2 * i + 1] = hex[digest[i] & 15];
        }
    }
}

static void Finish(napi_env env, napi_status status, void *data) {
    Resolution *resolution = data;
    napi_value result, path, accountId;
    if (status == napi_ok && !resolution->error && resolution->path &&
        napi_create_object(env, &result) == napi_ok &&
        napi_create_string_utf8(env, resolution->path, NAPI_AUTO_LENGTH, &path) == napi_ok &&
        napi_create_string_utf8(env, resolution->accountId, NAPI_AUTO_LENGTH, &accountId) == napi_ok &&
        napi_set_named_property(env, result, "path", path) == napi_ok &&
        napi_set_named_property(env, result, "accountId", accountId) == napi_ok) {
        napi_resolve_deferred(env, resolution->promise, result);
    } else {
        napi_value description;
        const char *message = resolution->error ? resolution->error : "Novalist could not resolve its iCloud Drive folder.";
        if (napi_create_string_utf8(env, message, NAPI_AUTO_LENGTH, &description) == napi_ok &&
            napi_create_error(env, NULL, description, &result) == napi_ok) {
            napi_reject_deferred(env, resolution->promise, result);
        }
    }
    napi_delete_async_work(env, resolution->work);
    free(resolution->path);
    free(resolution);
}

static napi_value GetFolder(napi_env env, napi_callback_info info) {
    Resolution *resolution = calloc(1, sizeof(Resolution));
    napi_value promise, job;
    if (resolution && napi_create_promise(env, &resolution->promise, &promise) == napi_ok &&
        napi_create_string_utf8(env, "Novalist iCloud Drive", NAPI_AUTO_LENGTH, &job) == napi_ok &&
        napi_create_async_work(env, NULL, job, Resolve, Finish, resolution, &resolution->work) == napi_ok &&
        napi_queue_async_work(env, resolution->work) == napi_ok) {
        return promise;
    }
    if (resolution && resolution->work) napi_delete_async_work(env, resolution->work);
    free(resolution);
    napi_throw_error(env, NULL, "Novalist could not start iCloud Drive access.");
    return NULL;
}

NAPI_MODULE_INIT() {
    napi_value getFolder;
    if (napi_create_function(env, "getFolder", NAPI_AUTO_LENGTH, GetFolder, NULL, &getFolder) != napi_ok ||
        napi_set_named_property(env, exports, "getFolder", getFolder) != napi_ok) {
        return NULL;
    }
    return exports;
}
