<?php
declare(strict_types=1);
define('BOMMENKOP_API', true);
header('Content-Type: application/json; charset=utf-8');
header('Cache-Control: no-store');
header('X-Content-Type-Options: nosniff');

function control_response(int $status, array $data): never {
    http_response_code($status);
    echo json_encode($data, JSON_THROW_ON_ERROR | JSON_INVALID_UTF8_SUBSTITUTE | JSON_UNESCAPED_SLASHES);
    exit;
}
function control_read(string $path, int $limit = 2097152): array {
    if (!is_file($path) || filesize($path) > $limit) control_response(409, ['error' => 'Cloud data is unavailable. Scan again.']);
    $value = json_decode((string) file_get_contents($path), true, 64, JSON_THROW_ON_ERROR);
    if (!is_array($value)) control_response(409, ['error' => 'Cloud data is unreadable.']);
    return $value;
}
function control_write(string $path, array $value): void {
    $temporary = $path . '.' . bin2hex(random_bytes(8)) . '.tmp';
    if (file_put_contents($temporary, json_encode($value, JSON_THROW_ON_ERROR | JSON_UNESCAPED_SLASHES), LOCK_EX) === false) throw new RuntimeException('write failed');
    chmod($temporary, 0600);
    if (!rename($temporary, $path)) throw new RuntimeException('commit failed');
}
function control_id(mixed $value): bool { return is_string($value) && preg_match('/^[0-9a-f]{32}$/D', $value) === 1; }
function control_job(string $root, string $id): array {
    $path = $root . '/jobs/' . $id . '/status.json';
    $state = control_read($path, 16777216);
    if (in_array($state['state'] ?? '', ['queued', 'running'], true) && is_file($root . '/active.json')) {
        $active = control_read($root . '/active.json');
        $pid = $active['id'] === $id ? ($active['pid'] ?? null) : null;
        if (is_int($pid) && $pid > 0 && function_exists('posix_kill')
            && time() - (int) ($active['startedAt'] ?? time()) > 15 && !posix_kill($pid, 0)) {
            $state = ['id' => $id, 'state' => 'failed', 'phase' => 'Cloud worker stopped', 'updatedAt' => gmdate('c'),
                'error' => 'The cloud worker stopped unexpectedly. Check recovery before starting another update.'];
            control_write($path, $state);
        }
    }
    return $state;
}

try {
    $configPath = __DIR__ . '/settings.php';
    if (!is_file($configPath)) control_response(503, ['error' => 'Release service setup is required.']);
    $config = require $configPath;
    $key = $_SERVER['HTTP_X_BOMMENKOP_PUBLISH_KEY'] ?? '';
    if (!is_string($key) || preg_match('/^[0-9a-fA-F]{64}$/D', $key) !== 1
        || !hash_equals($config['keyHash'], hash('sha256', $key))) control_response(401, ['error' => 'Connect this phone before using cloud updates.']);
    $method = $_SERVER['REQUEST_METHOD'] ?? '';
    if (!in_array($method, ['GET', 'POST'], true)) control_response(405, ['error' => 'Method not allowed.']);
    $root = dirname(__DIR__, 2) . '/.bommenkop-control'; // Outside the active /updates webroot.
    if (!is_dir($root) && !mkdir($root, 0700, true)) throw new RuntimeException('private directory failed');
    foreach (['jobs', 'releases', 'runtime', 'requests'] as $directory) {
        if (!is_dir($root . '/' . $directory)) mkdir($root . '/' . $directory, 0700);
    }
    if ($method === 'GET') {
        if (isset($_GET['job'])) {
            if (!control_id($_GET['job'])) control_response(422, ['error' => 'Invalid job identifier.']);
            control_response(200, control_job($root, $_GET['job']));
        }
        $active = is_file($root . '/active.json') ? control_read($root . '/active.json') : null;
        $status = $active && control_id($active['id'] ?? null) && is_file($root . '/jobs/' . $active['id'] . '/status.json')
            ? control_job($root, $active['id']) : null;
        $latest = is_file($root . '/latest-scan.json') ? control_read($root . '/latest-scan.json', 16777216) : null;
        control_response(200, ['ready' => is_file($root . '/runner.json') && is_file($root . '/connection.json'),
            'version' => '2.0.0', 'activeJob' => $status, 'lastScan' => $latest,
            'recoveryNeeded' => is_file($root . '/deployment-journal.json')
                && !in_array((control_read($root . '/deployment-journal.json', 16777216)['phase'] ?? ''), ['Complete', 'Rolled back'], true)]);
    }
    if (isset($_GET['install'])) {
        $upload = $_FILES['worker'] ?? null;
        $expected = $_SERVER['HTTP_X_BOMMENKOP_ARTIFACT_SHA256'] ?? '';
        if (preg_match('/^[0-9a-f]{64}$/D', $expected) !== 1) control_response(422, ['error' => 'Missing worker integrity hash.']);
        $release = $root . '/releases/' . $expected;
        if (!is_dir($release)) mkdir($release, 0700);
        $binary = $release . '/Bommenkop.Worker';
        if (is_array($upload)) {
            if ($upload['error'] !== UPLOAD_ERR_OK || !is_uploaded_file($upload['tmp_name'])
                || $upload['size'] < 1048576 || $upload['size'] > 157286400
                || !hash_equals($expected, hash_file('sha256', $upload['tmp_name']))) control_response(422, ['error' => 'Worker upload failed its integrity check.']);
            if (file_get_contents($upload['tmp_name'], false, null, 0, 4) !== "\x7fELF") control_response(422, ['error' => 'Expected the compiled Linux worker.']);
            if (!move_uploaded_file($upload['tmp_name'], $binary)) throw new RuntimeException('install failed');
        } elseif (!is_file($binary) || !hash_equals($expected, hash_file('sha256', $binary))) {
            control_response(422, ['error' => 'Upload the verified worker first.']);
        }
        chmod($binary, 0700);
        putenv('DOTNET_BUNDLE_EXTRACT_BASE_DIR=' . $root . '/runtime');
        putenv('DOTNET_GCHeapHardLimit=0C000000');
        putenv('DOTNET_GCRegionRange=18000000');
        putenv('DOTNET_GCRegionSize=100000');
        putenv('DOTNET_PROCESSOR_COUNT=2');
        putenv('DOTNET_EnableDiagnostics=0');
        $pipes = [];
        $process = proc_open([$binary, '--health'], [1 => ['pipe', 'w'], 2 => ['pipe', 'w']], $pipes);
        if (!is_resource($process)) control_response(503, ['error' => 'The web host could not start the worker.']);
        $output = stream_get_contents($pipes[1]); $diagnostic = stream_get_contents($pipes[2]);
        fclose($pipes[1]); fclose($pipes[2]); $code = proc_close($process);
        if ($code !== 0 || !str_contains($output, 'Bommenkop cloud worker 2.0.0')) {
            control_response(503, ['error' => 'Worker could not run on this host.', 'diagnostic' => substr($diagnostic, 0, 1500),
                'limits' => function_exists('posix_getrlimit') ? posix_getrlimit() : null,
                'procReadable' => is_readable('/proc/self/stat')]);
        }
        control_write($root . '/runner.json', ['binary' => $binary, 'sha256' => $expected]);
        control_response(200, ['installed' => true, 'version' => '2.0.0']);
    }
    $raw = file_get_contents('php://input', false, null, 0, 32769);
    if (!is_string($raw) || strlen($raw) > 32768) control_response(413, ['error' => 'Request too large.']);
    $request = json_decode($raw, true, 16, JSON_THROW_ON_ERROR);
    if (!is_array($request) || !is_string($request['action'] ?? null)) control_response(422, ['error' => 'Missing update action.']);
    $action = $request['action'];
    if ($action === 'configure') {
        $hostingKey = $request['hostingKey'] ?? '';
        if (!is_string($hostingKey) || strlen($hostingKey) < 24 || strlen($hostingKey) > 256 || preg_match('/\s/', $hostingKey)) control_response(422, ['error' => 'Invalid hosting Client API key.']);
        $curl = curl_init('https://game.koopjeserver.nl/api/client/servers/51fbd4e3/resources');
        curl_setopt_array($curl, [CURLOPT_RETURNTRANSFER => true, CURLOPT_FOLLOWLOCATION => false,
            CURLOPT_TIMEOUT => 20, CURLOPT_HTTPHEADER => ['Accept: application/json', 'Authorization: Bearer ' . $hostingKey]]);
        $body = curl_exec($curl); $status = curl_getinfo($curl, CURLINFO_HTTP_CODE); curl_close($curl);
        $resources = is_string($body) ? json_decode($body, true) : null;
        if ($status !== 200 || !is_array($resources) || !isset($resources['attributes']['current_state'])) control_response(422, ['error' => 'The hosting key could not read Bommenkop. No connection was saved.']);
        control_write($root . '/connection.json', ['hostingKey' => $hostingKey, 'publishingKey' => $key]);
        control_response(200, ['connected' => true]);
    }
    if (!in_array($action, ['scan', 'prepare', 'deploy', 'recover'], true)) control_response(422, ['error' => 'Unknown update action.']);
    if (!is_file($root . '/runner.json') || !is_file($root . '/connection.json')) control_response(503, ['error' => 'Cloud updater setup is incomplete.']);
    if ($action === 'prepare') {
        $selections = $request['selections'] ?? null;
        if (!is_array($selections) || !array_is_list($selections) || count($selections) < 1 || count($selections) > 20
            || count(array_unique($selections, SORT_REGULAR)) !== count($selections)) control_response(422, ['error' => 'Select one to twenty updates.']);
        foreach ($selections as $selection) if (!is_string($selection) || preg_match('/^[a-zA-Z0-9]{8}:[a-zA-Z0-9]{8}$/D', $selection) !== 1) control_response(422, ['error' => 'Invalid update selection.']);
    }
    if ($action === 'deploy' && (!control_id($request['planId'] ?? null)
        || !is_string($request['planDigest'] ?? null) || preg_match('/^[0-9a-f]{64}$/D', $request['planDigest']) !== 1)) control_response(422, ['error' => 'Review an update plan before deploying.']);
    $lock = fopen($root . '/dispatch.lock', 'c');
    if ($lock === false || !flock($lock, LOCK_EX)) throw new RuntimeException('dispatch failed');
    $requestId = $_SERVER['HTTP_IDEMPOTENCY_KEY'] ?? bin2hex(random_bytes(16));
    if (!control_id($requestId)) control_response(422, ['error' => 'Invalid request identifier.']);
    $receiptPath = $root . '/requests/' . $requestId . '.json';
    if (is_file($receiptPath)) {
        $receipt = control_read($receiptPath);
        if (!hash_equals($receipt['fingerprint'], hash('sha256', $raw))) control_response(409, ['error' => 'Request identifier already used for another action.']);
        flock($lock, LOCK_UN); fclose($lock);
        control_response(200, ['id' => $receipt['id']]);
    }
    if (is_file($root . '/active.json')) {
        $active = control_read($root . '/active.json');
        $path = $root . '/jobs/' . ($active['id'] ?? '') . '/status.json';
        if (is_file($path)) {
            $state = control_job($root, $active['id']);
            if (in_array($state['state'] ?? '', ['queued', 'running'], true)) {
                flock($lock, LOCK_UN); fclose($lock);
                control_response(409, ['error' => 'Another cloud update is running.', 'jobId' => $active['id']]);
            }
        }
    }
    $id = bin2hex(random_bytes(16)); $folder = $root . '/jobs/' . $id;
    mkdir($folder, 0700);
    control_write($folder . '/request.json', array_intersect_key($request, array_flip(['action', 'selections', 'planId', 'planDigest'])));
    control_write($folder . '/status.json', ['id' => $id, 'state' => 'queued', 'phase' => 'Starting cloud worker…', 'updatedAt' => gmdate('c')]);
    control_write($root . '/active.json', ['id' => $id]);
    control_write($receiptPath, ['id' => $id, 'fingerprint' => hash('sha256', $raw)]);
    $runner = control_read($root . '/runner.json');
    $command = 'DOTNET_GCHeapHardLimit=0C000000 DOTNET_GCRegionRange=18000000 DOTNET_GCRegionSize=100000 DOTNET_PROCESSOR_COUNT=2 DOTNET_EnableDiagnostics=0 DOTNET_BUNDLE_EXTRACT_BASE_DIR=' . escapeshellarg($root . '/runtime') . ' /usr/bin/nohup '
        . escapeshellarg($runner['binary']) . ' ' . escapeshellarg($root) . ' ' . escapeshellarg($id)
        . ' >' . escapeshellarg($folder . '/worker.log') . ' 2>&1 </dev/null & echo $!';
    $pid = trim((string) shell_exec($command));
    if (ctype_digit($pid)) control_write($root . '/active.json', ['id' => $id, 'pid' => (int) $pid, 'startedAt' => time()]);
    flock($lock, LOCK_UN); fclose($lock);
    if (!ctype_digit($pid)) {
        control_write($folder . '/status.json', ['id' => $id, 'state' => 'failed', 'phase' => 'Worker did not start', 'updatedAt' => gmdate('c'), 'error' => 'The web host refused to start the updater.']);
        control_response(503, ['error' => 'The web host refused to start the updater.']);
    }
    control_response(202, ['id' => $id]);
} catch (JsonException) { control_response(400, ['error' => 'Malformed control data.']); }
catch (Throwable $error) {
    error_log('Bommenkop cloud control failed: ' . $error::class);
    control_response(500, ['error' => 'Cloud control could not finish this request.']);
}
