#import <Cocoa/Cocoa.h>
#import <Network/Network.h>
#import <WebKit/WebKit.h>

static NSString *String(id value) {
    return [value isKindOfClass:NSString.class] ? value : @"";
}

static BOOL DramaHost(NSString *host) {
    for (NSString *domain in @[@"tiktok.com", @"tiktokdramacenter.com"]) {
        if ([host isEqualToString:domain] || [host hasSuffix:[@"." stringByAppendingString:domain]]) return YES;
    }
    return NO;
}

static NSHTTPCookie *Cookie(NSDictionary *item) {
    NSString *domain = String(item[@"domain"]).lowercaseString;
    NSString *host = [domain hasPrefix:@"."] ? [domain substringFromIndex:1] : domain;
    if (!DramaHost(host) || !String(item[@"name"]).length) return nil;
    NSMutableDictionary *properties = [@{
        NSHTTPCookieName: item[@"name"], NSHTTPCookieValue: String(item[@"value"]),
        NSHTTPCookiePath: String(item[@"path"]).length ? item[@"path"] : @"/",
        NSHTTPCookieOriginURL: [NSURL URLWithString:[@"https://" stringByAppendingString:host]]
    } mutableCopy];
    if ([domain hasPrefix:@"."]) properties[NSHTTPCookieDomain] = domain;
    if ([item[@"secure"] boolValue]) properties[NSHTTPCookieSecure] = @"TRUE";
    if ([item[@"httpOnly"] boolValue]) properties[@"HttpOnly"] = @"TRUE";
    if (String(item[@"sameSite"]).length) properties[NSHTTPCookieSameSitePolicy] = [item[@"sameSite"] lowercaseString];
    if ([item[@"expires"] doubleValue] > 0)
        properties[NSHTTPCookieExpires] = [NSDate dateWithTimeIntervalSince1970:[item[@"expires"] doubleValue]];
    return [NSHTTPCookie cookieWithProperties:properties];
}

static BOOL ConfigureProxy(WKWebsiteDataStore *store, NSString *server, NSString *user, NSString *password) {
    if (!server.length) return YES;
    if (@available(macOS 14.0, *)) {
        NSURL *url = [NSURL URLWithString:server];
        if (!url.host.length) return NO;
        NSString *scheme = url.scheme.lowercaseString;
        BOOL socks = [scheme isEqualToString:@"socks5"];
        BOOL tls = [scheme isEqualToString:@"https"];
        if (!socks && !tls && ![scheme isEqualToString:@"http"]) return NO;
        NSString *port = url.port.stringValue ?: (socks ? @"1080" : tls ? @"443" : @"80");
        nw_endpoint_t endpoint = nw_endpoint_create_host(url.host.UTF8String, port.UTF8String);
        nw_proxy_config_t proxy = socks ? nw_proxy_config_create_socksv5(endpoint)
            : nw_proxy_config_create_http_connect(endpoint, tls ? nw_tls_create_options() : nil);
        if (!proxy) return NO;
        if (user.length) nw_proxy_config_set_username_and_password(proxy, user.UTF8String, password.UTF8String ?: "");
        nw_proxy_config_set_failover_allowed(proxy, false);
        store.proxyConfigurations = @[proxy];
        return YES;
    }
    return NO;
}

@interface TTDramaPane : NSView <WKNavigationDelegate, WKUIDelegate>
@property(nonatomic, strong) WKWebView *web;
@property(nonatomic, strong) NSURL *home;
@property(nonatomic, strong) NSStackView *message;
@property(nonatomic) BOOL closed;
@end

@implementation TTDramaPane
- (void)showError:(NSString *)text canRetry:(BOOL)canRetry {
    [self.message removeFromSuperview];
    NSTextField *label = [NSTextField wrappingLabelWithString:text];
    label.preferredMaxLayoutWidth = 420;
    self.message = [NSStackView stackViewWithViews:@[label]];
    self.message.orientation = NSUserInterfaceLayoutOrientationVertical;
    if (canRetry) [self.message addArrangedSubview:[NSButton buttonWithTitle:@"重新加载" target:self action:@selector(retry)]];
    self.web.hidden = YES;
    [self addSubview:self.message];
    self.message.translatesAutoresizingMaskIntoConstraints = NO;
    [NSLayoutConstraint activateConstraints:@[[self.message.centerXAnchor constraintEqualToAnchor:self.centerXAnchor],
                                              [self.message.centerYAnchor constraintEqualToAnchor:self.centerYAnchor]]];
}
- (void)retry {
    [self.message removeFromSuperview];
    self.web.hidden = NO;
    [self.web loadRequest:[NSURLRequest requestWithURL:self.home]];
}
- (void)webView:(WKWebView *)web didFailProvisionalNavigation:(WKNavigation *)nav withError:(NSError *)error {
    if (!self.closed && error.code != NSURLErrorCancelled) [self showError:error.localizedDescription canRetry:YES];
}
- (void)webView:(WKWebView *)web didFailNavigation:(WKNavigation *)nav withError:(NSError *)error {
    [self webView:web didFailProvisionalNavigation:nav withError:error];
}
- (void)webViewWebContentProcessDidTerminate:(WKWebView *)web {
    if (!self.closed) [self showError:@"网页进程已退出。" canRetry:YES];
}
- (WKWebView *)webView:(WKWebView *)web createWebViewWithConfiguration:(WKWebViewConfiguration *)config
    forNavigationAction:(WKNavigationAction *)action windowFeatures:(WKWindowFeatures *)features {
    if (!action.targetFrame && [action.request.URL.scheme.lowercaseString isEqualToString:@"https"])
        [web loadRequest:action.request];
    return nil;
}
- (void)webView:(WKWebView *)web runOpenPanelWithParameters:(WKOpenPanelParameters *)params
    initiatedByFrame:(WKFrameInfo *)frame completionHandler:(void (^)(NSArray<NSURL *> *))completion {
    if (!self.window) { completion(nil); return; }
    NSOpenPanel *panel = NSOpenPanel.openPanel;
    panel.allowsMultipleSelection = params.allowsMultipleSelection;
    panel.canChooseDirectories = params.allowsDirectories;
    [panel beginSheetModalForWindow:self.window completionHandler:^(NSModalResponse response) {
        completion(response == NSModalResponseOK ? panel.URLs : nil);
    }];
}
@end

void *tt_browser_create(const char *url, const char *authFile, const char *proxy, const char *user, const char *password) {
    TTDramaPane *pane = [[TTDramaPane alloc] initWithFrame:NSMakeRect(0, 0, 1, 1)];
    @try {
        pane.home = [NSURL URLWithString:@(url)];
        WKWebViewConfiguration *config = [WKWebViewConfiguration new];
        config.websiteDataStore = WKWebsiteDataStore.nonPersistentDataStore;
        if (!ConfigureProxy(config.websiteDataStore, proxy ? @(proxy) : nil, user ? @(user) : nil,
                            password ? @(password) : nil)) {
            [pane showError:@"此账号代理无法用于内置浏览器。请使用 macOS 14 或更新版本，并检查 HTTP、HTTPS 或 SOCKS5 代理配置。" canRetry:NO];
            return (__bridge_retained void *)pane;
        }
        NSDictionary *state = @{};
        if ([NSFileManager.defaultManager fileExistsAtPath:@(authFile)]) {
            NSData *data = [NSData dataWithContentsOfFile:@(authFile)];
            state = data ? [NSJSONSerialization JSONObjectWithData:data options:0 error:nil] : nil;
            if (![state isKindOfClass:NSDictionary.class]) {
                [pane showError:@"读取当前账号授权文件失败，请重新登录。" canRetry:NO];
                return (__bridge_retained void *)pane;
            }
        }
        NSMutableDictionary *storage = [NSMutableDictionary dictionary];
        for (NSDictionary *entry in state[@"origins"]) {
            NSURL *origin = [NSURL URLWithString:String(entry[@"origin"])];
            if ([origin.scheme isEqualToString:@"https"] && DramaHost(origin.host.lowercaseString) &&
                [entry[@"localStorage"] isKindOfClass:NSArray.class])
                storage[entry[@"origin"]] = entry[@"localStorage"];
        }
        if (storage.count) {
            NSData *json = [NSJSONSerialization dataWithJSONObject:storage options:0 error:nil];
            NSString *script = [NSString stringWithFormat:
                @"(()=>{const rows=(%@)[location.origin];if(rows) for(const {name,value} of rows) if(localStorage.getItem(name)===null)localStorage.setItem(name,value)})()",
                [[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding]];
            [config.userContentController addUserScript:[[WKUserScript alloc] initWithSource:script
                injectionTime:WKUserScriptInjectionTimeAtDocumentStart forMainFrameOnly:YES
                inContentWorld:WKContentWorld.defaultClientWorld]];
        }
        pane.web = [[WKWebView alloc] initWithFrame:pane.bounds configuration:config];
        pane.web.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
        pane.web.navigationDelegate = pane;
        pane.web.UIDelegate = pane;
        [pane addSubview:pane.web];
        dispatch_group_t group = dispatch_group_create();
        for (NSDictionary *entry in state[@"cookies"]) {
            NSHTTPCookie *cookie = Cookie(entry);
            if (!cookie) continue;
            dispatch_group_enter(group);
            [config.websiteDataStore.httpCookieStore setCookie:cookie completionHandler:^{ dispatch_group_leave(group); }];
        }
        dispatch_group_notify(group, dispatch_get_main_queue(), ^{
            if (!pane.closed) [pane retry];
        });
    } @catch (NSException *exception) {
        [pane showError:@"无法初始化账号浏览器，请检查授权文件和代理配置。" canRetry:NO];
    }
    return (__bridge_retained void *)pane;
}

void tt_browser_release(void *view) {
    TTDramaPane *pane = (__bridge_transfer TTDramaPane *)view;
    pane.closed = YES;
    pane.web.navigationDelegate = nil;
    pane.web.UIDelegate = nil;
    [pane.web stopLoading];
    [pane removeFromSuperview];
}
