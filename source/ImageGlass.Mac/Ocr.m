#import <Vision/Vision.h>

char *chuRecognize(const void *bytes, int count) {
    @autoreleasepool {
        NSData *data = [NSData dataWithBytesNoCopy:(void *)bytes length:count freeWhenDone:NO];
        VNImageRequestHandler *handler = [[VNImageRequestHandler alloc] initWithData:data options:@{}];
        VNRecognizeTextRequest *request = [VNRecognizeTextRequest new];
        request.recognitionLevel = VNRequestTextRecognitionLevelAccurate;
        if (@available(macOS 11, *)) request.recognitionLanguages = @[@"zh-Hans", @"en-US", @"zh-Hant"];
        if (@available(macOS 13, *)) request.automaticallyDetectsLanguage = YES;
        if (![handler performRequests:@[request] error:nil]) return NULL;

        NSMutableString *output = [NSMutableString string];
        int line = 0;
        for (VNRecognizedTextObservation *obs in request.results) {
            VNRecognizedText *candidate = [obs topCandidates:1].firstObject;
            NSString *text = candidate.string;
            __block NSUInteger end = 0;
            [text enumerateSubstringsInRange:NSMakeRange(0, text.length)
                options:NSStringEnumerationByComposedCharacterSequences
                usingBlock:^(NSString *part, NSRange range, NSRange enclosing, BOOL *stop) {
                    if (![part stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet].length) return;
                    CGRect box = [candidate boundingBoxForRange:range error:nil].boundingBox;
                    if (CGRectIsEmpty(box)) box = obs.boundingBox;
                    [output appendFormat:@"%d\t%d\t%f\t%f\t%f\t%f\t%@\n", line, range.location > end,
                        box.origin.x, 1 - CGRectGetMaxY(box), box.size.width, box.size.height, part];
                    end = NSMaxRange(range);
                }];
            line++;
        }
        return strdup(output.UTF8String);
    }
}
