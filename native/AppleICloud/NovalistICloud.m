#import <CommonCrypto/CommonDigest.h>
#import <Foundation/Foundation.h>
#import <Security/SecTask.h>
#import <dispatch/dispatch.h>
#include <copyfile.h>
#include <errno.h>
#include <fcntl.h>
#include <node_api.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

typedef enum { ResolveFolder, ListItems, PrepareRevision, CommitRevision } Operation;

typedef struct {
    napi_async_work work;
    napi_deferred promise;
    Operation operation;
    char *arguments[4];
    char *value;
    char accountId[2 * CC_SHA256_DIGEST_LENGTH + 1];
    BOOL ready;
    const char *error;
} Request;

static NSString *const ContainerId = @"iCloud.com.novalist.fork";
static const char *const AccountChanged = "Sign in to the Apple Account used to set up this sync.";

static BOOL CanAccessContainer(void) {
    SecTaskRef task = SecTaskCreateFromSelf(NULL);
    if (!task) return NO;
    id containers = CFBridgingRelease(SecTaskCopyValueForEntitlement(
        task, CFSTR("com.apple.developer.ubiquity-container-identifiers"), NULL));
    CFRelease(task);
    return [containers isKindOfClass:[NSArray class]] && [containers containsObject:ContainerId];
}

static BOOL AccountId(id identity, char *result) {
    NSData *encoded = [NSKeyedArchiver archivedDataWithRootObject:identity requiringSecureCoding:NO error:NULL];
    if (!encoded || encoded.length == 0 || encoded.length > 65536) return NO;
    unsigned char digest[CC_SHA256_DIGEST_LENGTH];
    CC_SHA256(encoded.bytes, (CC_LONG)encoded.length, digest);
    const char *hex = "0123456789abcdef";
    for (size_t i = 0; i < sizeof(digest); i++) {
        result[2 * i] = hex[digest[i] >> 4];
        result[2 * i + 1] = hex[digest[i] & 15];
    }
    return YES;
}

static BOOL Match(NSString *name, NSString *pattern, NSUInteger maximum) {
    return name.length > 0 && name.length <= maximum &&
        [name rangeOfString:pattern options:NSRegularExpressionSearch].location != NSNotFound;
}

static BOOL IsProject(NSString *name) {
    return Match(name, @"^[^/\\\\:<>|\"?*[:cntrl:]]+ \\([0-9a-f]{8} Novalist Sync\\)\\z", 255);
}

static BOOL IsRevision(NSString *name) {
    return Match(name, @"^[0-9a-f]{32}\\.nvsync\\z", 39);
}

static NSArray<NSString *> *MetadataNames(NSURL *root, NSString *project, const char **error) {
    // The initial gathering notification includes cloud placeholders. A normal
    // directory listing cannot discover archive data absent from this device.
    dispatch_semaphore_t gathered = dispatch_semaphore_create(0);
    NSMetadataQuery *query = [[NSMetadataQuery alloc] init];
    __block id observer;
    __block NSArray<NSString *> *names;
    NSNotificationCenter *notifications = NSNotificationCenter.defaultCenter;
    void (^stop)(void) = ^{
        [query stopQuery];
        if (observer) {
            [notifications removeObserver:observer];
            observer = nil;
        }
    };
    dispatch_async(dispatch_get_main_queue(), ^{
        query.searchScopes = @[NSMetadataQueryUbiquitousDocumentsScope];
        query.predicate = [NSPredicate predicateWithFormat:@"%K LIKE %@", NSMetadataItemFSNameKey, @"*.nvsync"];
        observer = [notifications addObserverForName:NSMetadataQueryDidFinishGatheringNotification
            object:query queue:nil usingBlock:^(NSNotification *notification) {
                [query disableUpdates];
                NSString *prefix = [root.path.stringByResolvingSymlinksInPath stringByAppendingString:@"/"];
                NSMutableSet<NSString *> *found = [NSMutableSet set];
                for (NSMetadataItem *item in query.results) {
                    NSURL *url = [item valueForAttribute:NSMetadataItemURLKey];
                    NSString *path = url.path.stringByResolvingSymlinksInPath;
                    if (![path hasPrefix:prefix]) continue;
                    NSArray<NSString *> *parts = [[path substringFromIndex:prefix.length] componentsSeparatedByString:@"/"];
                    if (parts.count != 2 || !IsProject(parts[0]) || !IsRevision(parts[1])) continue;
                    if (!project) [found addObject:parts[0]];
                    else if ([project isEqualToString:parts[0]]) [found addObject:parts[1]];
                }
                names = [[found allObjects] sortedArrayUsingSelector:@selector(compare:)];
                stop();
                dispatch_semaphore_signal(gathered);
            }];
        if (![query startQuery]) {
            stop();
            dispatch_semaphore_signal(gathered);
        }
    });
    if (dispatch_semaphore_wait(gathered, dispatch_time(DISPATCH_TIME_NOW, 20 * NSEC_PER_SEC))) {
        dispatch_async(dispatch_get_main_queue(), stop);
        *error = "iCloud Drive is still discovering project revisions. Retry in a moment.";
        return nil;
    }
    if (!names) *error = "iCloud Drive could not start discovering project revisions.";
    return names;
}

static BOOL RejectLink(NSURL *url) {
    struct stat info;
    if (lstat(url.fileSystemRepresentation, &info) == 0) return S_ISLNK(info.st_mode);
    return errno != ENOENT;
}

static BOOL Prepare(NSFileManager *files, NSURL *revision, const char **error) {
    id status;
    BOOL haveStatus = [revision getResourceValue:&status forKey:NSURLUbiquitousItemDownloadingStatusKey error:NULL];
    struct stat info;
    BOOL readable = lstat(revision.fileSystemRepresentation, &info) == 0 && S_ISREG(info.st_mode);
#ifdef SF_DATALESS
    readable = readable && !(info.st_flags & SF_DATALESS);
#endif
    if (readable && (!haveStatus || [status isEqual:NSURLUbiquitousItemDownloadingStatusCurrent])) return YES;
    if (![files startDownloadingUbiquitousItemAtURL:revision error:NULL])
        *error = "iCloud Drive could not download a project revision.";
    return NO;
}

static int OpenStaging(NSFileManager *files, NSString *path) {
    NSString *name = path.lastPathComponent;
    NSString *parent = path.stringByDeletingLastPathComponent;
    if (![parent.stringByResolvingSymlinksInPath isEqualToString:files.temporaryDirectory.path.stringByResolvingSymlinksInPath] ||
        !Match(name, @"^\\.novalist-icloud-[0-9a-f]{32}\\.stage\\z", 64))
        return -1;
    int input = open(path.fileSystemRepresentation, O_RDONLY | O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK);
    if (input < 0) return -1;
    struct stat info;
    if (fstat(input, &info) == 0 && S_ISREG(info.st_mode) && info.st_uid == geteuid() && (info.st_mode & 077) == 0)
        return input;
    close(input);
    return -1;
}

static void Commit(NSFileManager *files, NSURL *revision, NSString *stagedPath, id identity, const char **error) {
    int input = OpenStaging(files, stagedPath);
    if (input < 0) {
        *error = "The iCloud staging file is invalid.";
        return;
    }
    __block const char *failure = "iCloud Drive could not publish the revision. Retry after checking the project folder.";
    NSFileCoordinator *coordinator = [[NSFileCoordinator alloc] initWithFilePresenter:nil];
    [coordinator coordinateWritingItemAtURL:revision options:0 error:NULL byAccessor:^(NSURL *target) {
        if (![target.path isEqualToString:revision.path] || RejectLink(target.URLByDeletingLastPathComponent) || RejectLink(target))
            return;
        NSString *stageName = [@".novalist-" stringByAppendingString:NSUUID.UUID.UUIDString];
        NSURL *temporary = [target.URLByDeletingLastPathComponent URLByAppendingPathComponent:stageName];
        const char *temporaryPath = temporary.fileSystemRepresentation;
        int output = open(temporaryPath, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC | O_NOFOLLOW, 0600);
        if (output < 0) return;
        BOOL copied = fcopyfile(input, output, NULL, COPYFILE_DATA) == 0 && fsync(output) == 0;
        close(output);
        if (copied) {
            if (![identity isEqual:files.ubiquityIdentityToken]) failure = AccountChanged;
            else if (renamex_np(temporaryPath, target.fileSystemRepresentation, RENAME_EXCL) == 0) failure = NULL;
        }
        unlink(temporaryPath);
    }];
    close(input);
    *error = failure;
}

static void Run(napi_env env, void *data) {
    Request *request = data;
    @autoreleasepool {
        if (!CanAccessContainer()) {
            request->error = "This build cannot access Novalist’s iCloud Drive folder. Install a build signed for Novalist’s iCloud container.";
            return;
        }
        NSFileManager *files = [[NSFileManager alloc] init];
        id identity = files.ubiquityIdentityToken;
        if (!identity) {
            request->error = "Sign in to your Apple Account and turn on iCloud Drive in System Settings.";
            return;
        }
        if (!AccountId(identity, request->accountId)) {
            request->error = "Novalist could not verify the iCloud account on this Mac.";
            return;
        }
        if (request->operation != ResolveFolder && strcmp(request->arguments[0], request->accountId)) {
            request->error = AccountChanged;
            return;
        }
        NSURL *container = [files URLForUbiquityContainerIdentifier:ContainerId];
        if (!container) {
            request->error = "Novalist could not open its iCloud Drive folder. Check iCloud Drive in System Settings and use a build signed for Novalist’s iCloud container.";
            return;
        }
        if (![identity isEqual:files.ubiquityIdentityToken]) {
            request->error = AccountChanged;
            return;
        }

        NSURL *documents = [container URLByAppendingPathComponent:@"Documents" isDirectory:YES];
        if (request->operation == ResolveFolder) {
            __block BOOL ready = NO;
            NSFileCoordinator *coordinator = [[NSFileCoordinator alloc] initWithFilePresenter:nil];
            [coordinator coordinateWritingItemAtURL:documents options:0 error:NULL byAccessor:^(NSURL *url) {
                ready = [files createDirectoryAtURL:url withIntermediateDirectories:YES attributes:nil error:NULL];
            }];
            if (ready && documents.fileSystemRepresentation) request->value = strdup(documents.fileSystemRepresentation);
            if (!request->value) request->error = "Novalist could not create its Documents folder in iCloud Drive.";
        } else {
            NSString *project = request->arguments[1] ? [NSString stringWithUTF8String:request->arguments[1]] : nil;
            if ((project && !IsProject(project)) || RejectLink(documents)) {
                request->error = "The iCloud project folder is invalid.";
                return;
            }
            if (request->operation == ListItems) {
                NSArray<NSString *> *names = MetadataNames(documents, project, &request->error);
                if (names) {
                    NSData *json = [NSJSONSerialization dataWithJSONObject:names options:0 error:NULL];
                    const char *text = [[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding].UTF8String;
                    if (text) request->value = strdup(text);
                }
            } else {
                NSString *name = [NSString stringWithUTF8String:request->arguments[2]];
                NSURL *directory = [documents URLByAppendingPathComponent:project isDirectory:YES];
                NSURL *revision = [directory URLByAppendingPathComponent:name isDirectory:NO];
                if (!IsRevision(name) || RejectLink(directory) || RejectLink(revision)) {
                    request->error = "The iCloud revision path is invalid.";
                    return;
                }
                if (request->operation == PrepareRevision)
                    request->ready = Prepare(files, revision, &request->error);
                else
                    Commit(files, revision, [NSString stringWithUTF8String:request->arguments[3]], identity, &request->error);
            }
        }
        if (![identity isEqual:files.ubiquityIdentityToken]) request->error = AccountChanged;
    }
}

static BOOL ReadResult(napi_env env, Request *request, napi_value *result) {
    switch (request->operation) {
        case ResolveFolder: {
            napi_value path, accountId;
            return request->value && napi_create_object(env, result) == napi_ok &&
                napi_create_string_utf8(env, request->value, NAPI_AUTO_LENGTH, &path) == napi_ok &&
                napi_create_string_utf8(env, request->accountId, NAPI_AUTO_LENGTH, &accountId) == napi_ok &&
                napi_set_named_property(env, *result, "path", path) == napi_ok &&
                napi_set_named_property(env, *result, "accountId", accountId) == napi_ok;
        }
        case ListItems:
            return request->value && napi_create_string_utf8(env, request->value, NAPI_AUTO_LENGTH, result) == napi_ok;
        case PrepareRevision:
            return napi_get_boolean(env, request->ready, result) == napi_ok;
        case CommitRevision:
            return napi_get_null(env, result) == napi_ok;
    }
    return NO;
}

static void Free(napi_env env, Request *request) {
    if (request->work) napi_delete_async_work(env, request->work);
    for (size_t i = 0; i < 4; i++) free(request->arguments[i]);
    free(request->value);
    free(request);
}

static void Finish(napi_env env, napi_status status, void *data) {
    Request *request = data;
    napi_value result;
    if (status == napi_ok && !request->error && ReadResult(env, request, &result)) {
        napi_resolve_deferred(env, request->promise, result);
    } else {
        napi_value description;
        const char *message = request->error ? request->error : "Novalist could not access its iCloud Drive folder.";
        if (napi_create_string_utf8(env, message, NAPI_AUTO_LENGTH, &description) == napi_ok &&
            napi_create_error(env, NULL, description, &result) == napi_ok)
            napi_reject_deferred(env, request->promise, result);
    }
    Free(env, request);
}

static BOOL ReadArgument(napi_env env, napi_value value, char **result) {
    size_t length, read;
    if (napi_get_value_string_utf8(env, value, NULL, 0, &length) != napi_ok || !length || length > 4096) return NO;
    *result = malloc(length + 1);
    return *result && napi_get_value_string_utf8(env, value, *result, length + 1, &read) == napi_ok &&
        read == length && strlen(*result) == length;
}

static BOOL Arguments(napi_env env, napi_callback_info info, Request *request) {
    napi_value arguments[4];
    size_t count = 4;
    void *kind;
    if (napi_get_cb_info(env, info, &count, arguments, NULL, &kind) != napi_ok) return NO;
    request->operation = (Operation)(uintptr_t)kind;
    const size_t expected[] = { 0, 2, 3, 4 };
    if (count != expected[request->operation]) return NO;
    for (size_t i = 0; i < count; i++) {
        napi_valuetype type;
        if (i == 1 && request->operation == ListItems && napi_typeof(env, arguments[i], &type) == napi_ok && type == napi_null) continue;
        if (!ReadArgument(env, arguments[i], &request->arguments[i])) return NO;
    }
    return YES;
}

static napi_value Dispatch(napi_env env, napi_callback_info info) {
    Request *request = calloc(1, sizeof(Request));
    napi_value promise, job;
    if (request && Arguments(env, info, request) && napi_create_promise(env, &request->promise, &promise) == napi_ok &&
        napi_create_string_utf8(env, "Novalist iCloud Drive", NAPI_AUTO_LENGTH, &job) == napi_ok &&
        napi_create_async_work(env, NULL, job, Run, Finish, request, &request->work) == napi_ok &&
        napi_queue_async_work(env, request->work) == napi_ok)
        return promise;
    if (request) Free(env, request);
    napi_throw_error(env, NULL, "Novalist could not start this iCloud Drive operation.");
    return NULL;
}

NAPI_MODULE_INIT() {
    const napi_property_descriptor operations[] = {
        { .utf8name = "getFolder", .method = Dispatch, .data = (void *)(uintptr_t)ResolveFolder },
        { .utf8name = "list", .method = Dispatch, .data = (void *)(uintptr_t)ListItems },
        { .utf8name = "prepareRead", .method = Dispatch, .data = (void *)(uintptr_t)PrepareRevision },
        { .utf8name = "commit", .method = Dispatch, .data = (void *)(uintptr_t)CommitRevision }
    };
    return napi_define_properties(env, exports, sizeof(operations) / sizeof(operations[0]), operations) == napi_ok
        ? exports : NULL;
}
