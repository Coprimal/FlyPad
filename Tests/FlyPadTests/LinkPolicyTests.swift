import Foundation
import Testing

// App/Core is compiled into this hostless bundle, so its types are used directly.

@Suite struct LinkPolicyTests {
    @Test func webAndMailLinksOpen() {
        for href in ["http://example.com/a?b=1", "HTTPS://example.com", "mailto:someone@example.com"] {
            #expect(LinkPolicy.decide(href) == .open(URL(string: href)!), "\(href)")
        }
    }

    @Test func fileScriptAndCustomSchemesAreRefused() {
        #expect(LinkPolicy.decide("file:///etc/passwd") == .refuse(scheme: "file"))
        #expect(LinkPolicy.decide("JavaScript:alert(1)") == .refuse(scheme: "javascript"))
        #expect(LinkPolicy.decide("flypad-x://open?path=/tmp") == .refuse(scheme: "flypad-x"))
    }
}
