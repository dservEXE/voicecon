#import <AVFoundation/AVFoundation.h>
#import <AudioToolbox/AudioToolbox.h>
#import <Security/Security.h>
#import <ScreenCaptureKit/ScreenCaptureKit.h>
#import <AppKit/AppKit.h>
#import <VideoToolbox/VideoToolbox.h>
#import <CoreImage/CoreImage.h>

int profileKey(unsigned char *key) {
    @autoreleasepool {
        NSDictionary *query = @{(__bridge id)kSecClass: (__bridge id)kSecClassGenericPassword,
            (__bridge id)kSecAttrService: @"com.dservexe.voicecon", (__bridge id)kSecAttrAccount: @"profile-v1",
            (__bridge id)kSecReturnData: @YES};
        CFTypeRef found = NULL;
        OSStatus result = SecItemCopyMatching((__bridge CFDictionaryRef)query, &found);
        if (result == errSecItemNotFound) {
            if (SecRandomCopyBytes(kSecRandomDefault, 32, key)) return errSecNotAvailable;
            NSMutableDictionary *add = [query mutableCopy];
            [add removeObjectForKey:(__bridge id)kSecReturnData];
            add[(__bridge id)kSecValueData] = [NSData dataWithBytes:key length:32];
            return SecItemAdd((__bridge CFDictionaryRef)add, NULL);
        }
        if (result != errSecSuccess) return result;
        NSData *bytes = CFBridgingRelease(found);
        if (bytes.length != 32) return errSecDecode;
        memcpy(key, bytes.bytes, 32);
        return 0;
    }
}

int microphoneAllowed(void) {
    // Called on a worker, never wait on the AppKit thread.
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block BOOL ok = NO;
    [AVCaptureDevice requestAccessForMediaType:AVMediaTypeAudio completionHandler:^(BOOL granted) {
        ok = granted;
        dispatch_semaphore_signal(done);
    }];
    dispatch_semaphore_wait(done, DISPATCH_TIME_FOREVER);
    return ok;
}

typedef void (*Transfer)(void *, int);
static void play(void *ctx, AudioQueueRef queue, AudioQueueBufferRef buffer) {
    buffer->mAudioDataByteSize = buffer->mAudioDataBytesCapacity;
    ((Transfer)ctx)(buffer->mAudioData, buffer->mAudioDataByteSize);
    AudioQueueEnqueueBuffer(queue, buffer, 0, NULL);
}
static void record(void *ctx, AudioQueueRef queue, AudioQueueBufferRef buffer,
                   const AudioTimeStamp *time, UInt32 count, const AudioStreamPacketDescription *packets) {
    ((Transfer)ctx)(buffer->mAudioData, buffer->mAudioDataByteSize);
    AudioQueueEnqueueBuffer(queue, buffer, 0, NULL);
}
void endAudio(AudioQueueRef queue) {
    AudioQueueStop(queue, true);
    AudioQueueDispose(queue, true);
}
AudioQueueRef startAudio(int input, int rate, int channels, Transfer callback) {
    AudioStreamBasicDescription fmt = {rate, kAudioFormatLinearPCM,
        kLinearPCMFormatFlagIsSignedInteger | kLinearPCMFormatFlagIsPacked,
        channels * 2, 1, channels * 2, channels, 16, 0};
    AudioQueueRef queue = NULL;
    OSStatus status = input ? AudioQueueNewInput(&fmt, record, callback, NULL, NULL, 0, &queue)
                            : AudioQueueNewOutput(&fmt, play, callback, NULL, NULL, 0, &queue);
    if (status) return NULL;
    for (int i = 0; i < 3; i++) {
        AudioQueueBufferRef block;
        if (AudioQueueAllocateBuffer(queue, rate / 50 * channels * 2, &block)) goto failed;
        if (input) {
            if (AudioQueueEnqueueBuffer(queue, block, 0, NULL)) goto failed;
        } else play(callback, queue, block);
    }
    if (!AudioQueueStart(queue, NULL)) return queue;
failed:
    endAudio(queue);
    return NULL;
}
void alertUser(void) {
    NSBeep();
    [NSApp requestUserAttention:NSInformationalRequest];
}

// ScreenCaptureKit callbacks run on a system queue. These entry points are called on workers only.
void *mainScreen(void) {
    @autoreleasepool {
        if (!CGPreflightScreenCaptureAccess() && !CGRequestScreenCaptureAccess()) return NULL;
        dispatch_semaphore_t done = dispatch_semaphore_create(0);
        __block SCContentFilter *filter = nil;
        CGDirectDisplayID main = CGMainDisplayID();
        [SCShareableContent getShareableContentExcludingDesktopWindows:NO onScreenWindowsOnly:YES
          completionHandler:^(SCShareableContent *content, NSError *error) {
            for (SCDisplay *display in content.displays) {
                if (display.displayID == main)
                    filter = [[SCContentFilter alloc] initWithDisplay:display excludingWindows:@[]];
            }
            dispatch_semaphore_signal(done);
        }];
        if (dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, 10 * NSEC_PER_SEC))) return NULL;
        return (__bridge_retained void *)filter;
    }
}
void closeScreen(void *handle) { CFRelease(handle); }
int screenshot(void *handle, unsigned char *dest) {
    @autoreleasepool {
        SCContentFilter *filter = (__bridge SCContentFilter *)handle;
        dispatch_semaphore_t done = dispatch_semaphore_create(0);
        SCStreamConfiguration *config = [SCStreamConfiguration new];
        CGSize size = filter.contentRect.size;
        if (size.width < 1 || size.height < 1) return 0;
        double scale = MIN(1280.0 / size.width, 720.0 / size.height);
        config.width = floor(size.width * scale);
        config.height = floor(size.height * scale);
        config.showsCursor = YES;
        __block NSData *frame = nil;
        [SCScreenshotManager captureImageWithFilter:filter configuration:config
          completionHandler:^(CGImageRef image, NSError *error) {
            if (image && CGImageGetWidth(image) <= 1280 && CGImageGetHeight(image) <= 720) {
                NSBitmapImageRep *bitmap = [[NSBitmapImageRep alloc] initWithCGImage:image];
                for (double quality = 0.62; quality > 0.01; quality -= 0.15) {
                    frame = [bitmap representationUsingType:NSBitmapImageFileTypeJPEG
                         properties:@{NSImageCompressionFactor:@(quality)}];
                    if (frame.length <= 47000) break;
                }
            }
            dispatch_semaphore_signal(done);
        }];
        if (dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, 3 * NSEC_PER_SEC))) return -1;
        if (!frame) return -1;
        if (frame.length > 47000) return 0;
        memcpy(dest, frame.bytes, frame.length);
        return (int)frame.length;
    }
}

typedef struct {
    VTDecompressionSessionRef session;
    CMVideoFormatDescriptionRef format;
} Decoder;
void closeDecoder(Decoder *decoder) {
    if (decoder->session) {
        VTDecompressionSessionInvalidate(decoder->session);
        CFRelease(decoder->session);
    }
    if (decoder->format) CFRelease(decoder->format);
    free(decoder);
}
Decoder *openDecoder(uint8_t *sps, int ns, uint8_t *pps, int np) {
    const uint8_t *sets[] = {sps, pps};
    size_t sizes[] = {ns, np};
    Decoder *decoder = calloc(1, sizeof(Decoder));
    if (!decoder) return NULL;
    if (CMVideoFormatDescriptionCreateFromH264ParameterSets(NULL, 2, sets, sizes, 4, &decoder->format)) {
        closeDecoder(decoder); return NULL;
    }
    CMVideoDimensions dim = CMVideoFormatDescriptionGetDimensions(decoder->format);
    NSDictionary *attrs = @{(__bridge id)kCVPixelBufferPixelFormatTypeKey:@(kCVPixelFormatType_32BGRA)};
    if (dim.width < 2 || dim.height < 2 || dim.width > 7680 || dim.height > 4320 ||
        VTDecompressionSessionCreate(NULL, decoder->format, NULL, (__bridge CFDictionaryRef)attrs, NULL, &decoder->session)) {
        closeDecoder(decoder); return NULL;
    }
    return decoder;
}
int decode(Decoder *decoder, uint8_t *data, int count, Transfer output) {
    @autoreleasepool {
        CMBlockBufferRef block = NULL;
        CMSampleBufferRef sample = NULL;
        size_t length = count;
        OSStatus status = CMBlockBufferCreateWithMemoryBlock(NULL, NULL, length, NULL, NULL, 0, length, 0, &block);
        if (!status) status = CMBlockBufferReplaceDataBytes(data, block, 0, length);
        if (!status) status = CMSampleBufferCreateReady(NULL, block, decoder->format, 1, 0, NULL, 1, &length, &sample);
        __block int bytes = 0;
        if (!status) status = VTDecompressionSessionDecodeFrameWithOutputHandler(decoder->session, sample, 0, NULL,
            ^(OSStatus err, VTDecodeInfoFlags flags, CVImageBufferRef image, CMTime pts, CMTime duration) {
                if (err || !image) return;
                CIImage *ci = [CIImage imageWithCVPixelBuffer:image];
                static CIContext *context;
                static dispatch_once_t once;
                dispatch_once(&once, ^{ context = [CIContext contextWithOptions:nil]; });
                CGColorSpaceRef space = CGColorSpaceCreateDeviceRGB();
                NSData *jpeg = [context JPEGRepresentationOfImage:ci colorSpace:space options:@{}];
                CGColorSpaceRelease(space);
                if (jpeg.length && jpeg.length <= 16000000) {
                    bytes = (int)jpeg.length;
                    output((void *)jpeg.bytes, bytes);
                }
            });
        if (sample) CFRelease(sample);
        if (block) CFRelease(block);
        return status ? -1 : bytes;
    }
}
