// Copied beside the bundled driver's sources by the gateway workflow.
package _139

import (
	"encoding/json"
	"testing"
)

func TestFilerMobileCloudLoginContract(t *testing.T) {
	for _, tc := range []struct {
		name    string
		payload string
		accept  bool
	}{
		{"previous relay payload", `{"refresh_token":"fixture","use_online_api":true,"api_url_address":"https://example.invalid/renewapi"}`, false},
		{"driver authorization field", `{"authorization":"fixture"}`, true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			d := new(Yun139)
			if err := json.Unmarshal([]byte(tc.payload), d.GetAddition()); err != nil {
				t.Fatal(err)
			}
			// This is the driver's offline preflight, not an account sign-in.
			_, err := d.credentialState()
			if (err == nil) != tc.accept {
				t.Fatalf("credential acceptance = %v, want %v", err == nil, tc.accept)
			}
		})
	}
}
